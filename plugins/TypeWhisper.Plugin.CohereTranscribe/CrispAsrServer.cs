using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.Processes;

namespace TypeWhisper.Plugin.CohereTranscribe;

/// <param name="CudaLibraryPath">The folders holding cudart and cuBLAS for the CUDA build, colon-separated.</param>
internal sealed record CrispAsrLaunch(
    string ModelId,
    string ExecutablePath,
    CohereModelPaths ModelPaths,
    CrispAsrBackend Backend,
    int ThreadCount,
    string CacheDirectory,
    string? CudaLibraryPath = null
)
{
    internal CohereModelFamily Family => CohereModelCatalog.Resolve(ModelId).Family;
}

/// <summary>CrispASR lost some or all of a transcription, mostly for lack of memory, but may have reported success.</summary>
internal sealed class CrispAsrLostTranscriptionException(CrispAsrBackend backend, string message)
    : PluginRequestException(message, PluginRequestFailureKind.Unknown)
{
    internal CrispAsrBackend Backend { get; } = backend;
}

internal interface ICrispAsrServer : IDisposable
{
    bool IsRunning { get; }

    /// <summary>The device CrispASR reported it runs on, which is the CPU when it found no requested GPU.</summary>
    CrispAsrBackend? ActiveBackend { get; }

    string? ModelId { get; }

    Task StartAsync(CrispAsrLaunch launch, CancellationToken ct);

    Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, CancellationToken ct);

    Task StopAsync();
}

/// <summary>
///     Runs <c>crispasr --server</c> on a random loopback port with a per-start API key, so the model stays loaded
///     between dictations.
/// </summary>
internal sealed partial class CrispAsrServer : ICrispAsrServer
{
    private static readonly TimeSpan s_startupTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_shutdownTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_diagnosticsTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan s_requestLogTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Starts CrispASR and stops it once standard input closes, which happens when the process that started it
    ///     exits, even by a crash, so a loaded model never outlives the app. <c>$0</c> is the executable.
    /// </summary>
    internal const string LauncherScript =
        """
        exec 3<&0 </dev/null
        "$0" "$@" 3<&- &
        child=$!
        { while read -r _ <&3; do :; done; kill -KILL "$child" 2>/dev/null; } &
        watcher=$!
        wait "$child"
        status=$?
        kill "$watcher" 2>/dev/null
        exit "$status"
        """;

    private readonly Func<IPluginProcessSupervisor> _processes;
    private readonly Action<PluginLogLevel, string> _log;
    private readonly HttpClient _http;
    private readonly VulkanDeviceSelector _vulkanDevices;
    private readonly Lock _outputLock = new();
    private readonly Queue<string> _outputTail = new();
    private RequestLog? _requestLog;
    private Task _outputPump = Task.CompletedTask;

    private IPluginProcessSession? _session;
    private string? _baseUrl;
    private string? _apiKey;
    private int _port;
    private int? _serverPid;
    private CohereModelFamily _family;
    private CrispAsrBackend _requestedBackend;
    // -1 until CrispASR names its device; written by the output pump.
    private int _reportedBackend = -1;

    internal CrispAsrServer(Func<IPluginProcessSupervisor> processes, Action<PluginLogLevel, string> log)
    {
        _processes = processes;
        _log = log;
        _vulkanDevices = new VulkanDeviceSelector(RunDiagnosticsAsync, log);
        _http = new HttpClient(CreateHandler(IsListenerOurs)) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public bool IsRunning => _session is { Completion.IsCompleted: false } && _baseUrl is not null;

    // Read live: the output pump can reach CrispASR's device line just after the health check succeeds.
    public CrispAsrBackend? ActiveBackend =>
        ModelId is null ? null
        : Volatile.Read(ref _reportedBackend) is >= 0 and var reported ? (CrispAsrBackend)reported
        : _requestedBackend;

    public string? ModelId { get; private set; }

    public async Task StartAsync(CrispAsrLaunch launch, CancellationToken ct)
    {
        // Another program can take the reserved port before CrispASR binds it; try a new one.
        for (var attempt = 0;; attempt++)
        {
            try
            {
                await StartAttemptAsync(launch, ct).ConfigureAwait(false);
                return;
            }
            catch (PortCollisionException) when (attempt < 2)
            {
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private async Task StartAttemptAsync(CrispAsrLaunch launch, CancellationToken ct)
    {
        await StopAsync().ConfigureAwait(false);
        if (!File.Exists(launch.ExecutablePath))
            throw new FileNotFoundException("The CrispASR runtime is missing.", launch.ExecutablePath);
        Directory.CreateDirectory(launch.CacheDirectory);

        var port = ReserveLoopbackPort();
        var apiKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var device = launch.Backend == CrispAsrBackend.Vulkan
            ? await _vulkanDevices.SelectAsync(launch.ExecutablePath, ct).ConfigureAwait(false)
            : null;
        var command = new ProcessCommand(
            "/bin/sh",
            ["-c", LauncherScript, launch.ExecutablePath, .. BuildArguments(launch, port, device)],
            BuildEnvironment(launch, apiKey, Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")),
            Path.GetDirectoryName(launch.ExecutablePath));

        var started = _processes().StartSession(command, new ProcessSessionOptions(
            RedirectStandardInput: true,
            StandardOutput: ProcessSessionOutputMode.Lines,
            StandardError: ProcessSessionOutputMode.Lines));
        var session = started.Session
                      ?? throw new InvalidOperationException($"CrispASR did not start: {started.StartError}");
        // Under the lock the pump checks against, so a stopped session's late lines never reach this one.
        lock (_outputLock)
        {
            _session = session;
            _outputTail.Clear();
            Volatile.Write(ref _reportedBackend, -1);
        }

        _outputPump = PumpOutputAsync(session);
        _baseUrl = $"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}";
        _apiKey = apiKey;
        _port = port;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(s_startupTimeout);
            await WaitUntilReadyAsync(session, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            var output = OutputTail();
            await StopAsync().ConfigureAwait(false);
            throw new TimeoutException(
                $"CrispASR did not become ready within {s_startupTimeout.TotalMinutes:0} minutes.{output}", ex);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }

        _family = launch.Family;
        _requestedBackend = launch.Backend;
        ModelId = launch.ModelId;
        _log(PluginLogLevel.Info,
            $"CrispASR {CrispAsrRuntimeCatalog.Version} loaded {launch.ModelId} on {ActiveBackend} (requested {launch.Backend}).");
    }

    public async Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, CancellationToken ct)
    {
        if (!IsRunning || _baseUrl is null || _apiKey is null)
            throw new InvalidOperationException("The local Cohere Transcribe model is not loaded.");

        // A server that stops answering would otherwise hold the plugin's lock until the app exits.
        var timeout = TranscriptionTimeout(wavAudio.Length);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var backend = ActiveBackend ?? _requestedBackend;
        // CrispASR logs the file name, which tells this request's lines from an earlier one's.
        var log = new RequestLog($"{Guid.NewGuid():N}.wav");
        lock (_outputLock)
            _requestLog = log;
        try
        {
            using var request = CreateRequest(_baseUrl, _apiKey, ModelId!, _family, wavAudio, language, log.FileName);
            using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_http, request, deadline.Token)
                .ConfigureAwait(false);
            var result = ParseResponse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false));
            return await IsLostAsync(result, backend, log, ct).ConfigureAwait(false)
                ? throw Lost(backend, log)
                : result;
        }
        catch (OperationCanceledException ex)
        {
            // CrispASR cannot cancel a decode; stopping it is the only way to end the work.
            await StopAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                throw;
            throw new TimeoutException(
                $"CrispASR did not answer within {timeout.TotalSeconds:0} seconds and was stopped.", ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException
                                       or PluginRequestException { FailureKind: PluginRequestFailureKind.Network })
        {
            // Closes the output, so everything CrispASR logged is read before StopAsync drops the session.
            _session?.Terminate();
            await ReadToEndAsync(log, ct).ConfigureAwait(false);
            // The caller restarts the server and retries once.
            await StopAsync().ConfigureAwait(false);
            if (log.AllocationFailure is not null)
                throw Lost(backend, log);
            throw;
        }
        catch (PluginRequestException ex) when (ex.FailureKind == PluginRequestFailureKind.ServerError)
        {
            await ReadToEndAsync(log, ct).ConfigureAwait(false);
            if (log.AllocationFailure is not null)
                throw Lost(backend, log);
            throw;
        }
    }

    /// <summary>
    ///     Whether CrispASR answered 200 after failing. Transcribe 2 returns one segment for any clip it decoded, even
    ///     a silent one, and none when any part failed; clips too short for one 10 ms frame also have none. 03-2026
    ///     drops only the failed parts and returns no segments for silence, so just its log tells. Without a complete
    ///     log its answer counts as lost, except for text from the CPU, which nothing could replace.
    /// </summary>
    private async Task<bool> IsLostAsync(
        PluginTranscriptionResult result,
        CrispAsrBackend backend,
        RequestLog log,
        CancellationToken ct
    )
    {
        var isTranscribe2 = _family == CohereModelFamily.Transcribe2;
        if (isTranscribe2 && result is not { Text: "", Segments.Count: 0, DurationSeconds: > 0.01 })
            return false;

        var complete = await ReadToEndAsync(log, ct).ConfigureAwait(false);
        if (!complete)
            _log(PluginLogLevel.Warning, $"CrispASR on {backend} did not log the end of a transcription, so text may be missing.");
        return isTranscribe2
               || log.AllocationFailure is not null
               || !complete && (backend != CrispAsrBackend.Cpu || result.Text.Length == 0);
    }

    /// <summary>
    ///     Waits for the request's last log line, which can be read after the answer it belongs to. False when it did
    ///     not come. Cancelling stops CrispASR here, because a caller in a catch block has no handler for it.
    /// </summary>
    private async Task<bool> ReadToEndAsync(RequestLog log, CancellationToken ct)
    {
        try
        {
            await Task.WhenAny(log.Ended, _outputPump).WaitAsync(s_requestLogTimeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The caller decides what an incomplete log means.
        }
        catch (OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }

        return log.Ended.IsCompleted;
    }

    private CrispAsrLostTranscriptionException Lost(CrispAsrBackend backend, RequestLog log)
    {
        _log(PluginLogLevel.Warning,
            $"CrispASR lost a transcription on {backend}: {log.AllocationFailure ?? "no failed allocation logged"}");
        return new CrispAsrLostTranscriptionException(backend, log.AllocationFailure is null
            ? "CrispASR did not return the whole transcription."
            : "CrispASR ran out of memory.");
    }

    /// <summary>The budget the host gives a worker: two minutes plus ten times the 16 kHz mono PCM16 audio.</summary>
    internal static TimeSpan TranscriptionTimeout(int wavBytes) =>
        TimeSpan.FromSeconds(120 + 10d * wavBytes / (16000 * 2d));

    public async Task StopAsync()
    {
        var session = _session;
        _session = null;
        _baseUrl = null;
        _apiKey = null;
        _serverPid = null;
        ModelId = null;
        if (session is null)
            return;

        session.Terminate();
        try
        {
            await session.Completion.WaitAsync(s_shutdownTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log(PluginLogLevel.Warning, "Timed out while stopping the local CrispASR process.");
        }

        await session.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _http.Dispose();
    }

    internal static IReadOnlyList<string> BuildArguments(CrispAsrLaunch launch, int port, int? vulkanDevice)
    {
        var arguments = new List<string>
        {
            "--server",
            "--backend", launch.Family == CohereModelFamily.Transcribe2 ? "cohere_v2" : "cohere",
            "--model", launch.ModelPaths.Weights,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--language", "auto",
        };
        switch (launch.Family)
        {
            case CohereModelFamily.Transcribe2:
                // Clean mode drops fillers. No VAD: upstream measured it as less accurate and slower for Transcribe 2.
                arguments.AddRange(["--transcript-mode", "clean"]);
                break;
            case CohereModelFamily.Transcribe03_2026:
                arguments.AddRange([
                    "--lid-backend", "ecapa", "--lid-model", launch.ModelPaths.LanguageIdModel,
                    "--vad", "--vad-model", launch.ModelPaths.VadModel, "--strict-pipeline", "--require-vad",
                ]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(launch), launch.Family, null);
        }

        arguments.AddRange([
            "--threads", launch.ThreadCount.ToString(CultureInfo.InvariantCulture),
            "--gpu-backend", launch.Backend switch
            {
                CrispAsrBackend.Cuda => "cuda",
                CrispAsrBackend.Vulkan => "vulkan",
                _ => "cpu",
            },
        ]);
        switch (launch.Backend)
        {
            case CrispAsrBackend.Cpu:
                arguments.Add("--no-gpu");
                break;
            case CrispAsrBackend.Vulkan when vulkanDevice is { } device:
                arguments.AddRange(["--device", device.ToString(CultureInfo.InvariantCulture)]);
                break;
            case CrispAsrBackend.Cuda:
            case CrispAsrBackend.Vulkan:
            default:
                break;
        }

        return arguments;
    }

    /// <summary>
    ///     The key goes in the environment, where other users cannot read it, unlike the command line. The runtime's
    ///     folder leads the library path, so its bundled libraries win over any the app inherited.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> BuildEnvironment(
        CrispAsrLaunch launch,
        string apiKey,
        string? inheritedLibraryPath
    )
    {
        return new Dictionary<string, string>
        {
            ["CRISPASR_API_KEYS"] = apiKey,
            ["CRISPASR_CACHE_DIR"] = launch.CacheDirectory,
            ["LD_LIBRARY_PATH"] = LibraryPath(launch.ExecutablePath, launch.CudaLibraryPath, inheritedLibraryPath),
        };
    }

    private static string LibraryPath(string executablePath, string? cudaLibraryPath, string? inheritedLibraryPath) =>
        string.Join(':', new[] { Path.GetDirectoryName(executablePath), cudaLibraryPath, inheritedLibraryPath }
            .Where(path => !string.IsNullOrEmpty(path)));

    /// <summary>
    ///     Builds the transcription request. Transcribe 2 always names the language, <c>auto</c> when none is chosen,
    ///     and asks for word times; 03-2026 omits an automatic language, which its ECAPA model then detects.
    /// </summary>
    internal static HttpRequestMessage CreateRequest(
        string baseUrl,
        string apiKey,
        string modelId,
        CohereModelFamily family,
        byte[] wavAudio,
        string? language,
        string fileName = "audio.wav"
    )
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(wavAudio);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(file, "file", fileName);
        content.Add(new StringContent(modelId), "model");
        content.Add(new StringContent("verbose_json"), "response_format");
        if (family == CohereModelFamily.Transcribe2)
        {
            content.Add(new StringContent(language ?? AutoLanguage), "language");
            content.Add(new StringContent("word"), "timestamp_granularities[]");
        }
        else if (language is not null)
        {
            content.Add(new StringContent(language), "language");
        }

        var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/audio/transcriptions") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    /// <summary>
    ///     Reads a verbose_json answer. With <c>language=auto</c> Transcribe 2 reports <c>auto</c> rather than what it
    ///     detected, so no language is reported then. Malformed segments and words are skipped, never the text.
    /// </summary>
    internal static PluginTranscriptionResult ParseResponse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("text", out var textElement)
            || textElement.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("CrispASR returned no transcript text.");

        // 03-2026's ECAPA model knows 107 languages and can name one Cohere does not transcribe, such as "lb" for
        // German speech; only the 14 Cohere languages are reported.
        var language = root.TryGetProperty("language", out var languageElement)
                       && languageElement.ValueKind == JsonValueKind.String
                       && languageElement.GetString()?.ToLowerInvariant() is { } reported
                       && CohereModelCatalog.Languages.Contains(reported)
            ? reported
            : null;
        var result = new PluginTranscriptionResult(
            textElement.GetString()!.Trim(), language, Seconds(root, "duration") ?? 0, null);
        if (!root.TryGetProperty("segments", out var segmentsElement) || segmentsElement.ValueKind != JsonValueKind.Array)
            return result;

        var segments = new List<PluginTranscriptionSegment>();
        var words = new List<VocabularyTokenTiming>();
        // ReSharper disable once ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator -- only the guard converts; the body fills two lists and LINQ would box the JsonElement.ArrayEnumerator.
        foreach (var segment in segmentsElement.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object)
                continue;
            if (segment.TryGetProperty("text", out var segmentText) && segmentText.ValueKind == JsonValueKind.String
                && Seconds(segment, "start") is { } start && Seconds(segment, "end") is { } end && end >= start)
                segments.Add(new PluginTranscriptionSegment(segmentText.GetString()!.Trim(), start, end));
            AddWords(segment, words);
        }

        return result with { Segments = segments, TokenTimings = words };
    }

    private const string AutoLanguage = "auto";

    private static void AddWords(JsonElement segment, List<VocabularyTokenTiming> words)
    {
        if (!segment.TryGetProperty("words", out var array) || array.ValueKind != JsonValueKind.Array)
            return;
        foreach (var word in array.EnumerateArray())
        {
            if (word.ValueKind == JsonValueKind.Object
                && word.TryGetProperty("word", out var text) && text.ValueKind == JsonValueKind.String
                && text.GetString() is { } value && !string.IsNullOrWhiteSpace(value)
                && Seconds(word, "start") is { } start && Seconds(word, "end") is { } end && end >= start)
                words.Add(new VocabularyTokenTiming(value.Trim(), start, end));
        }
    }

    private static double? Seconds(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        double number;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (!value.TryGetDouble(out number))
                return null;
        }
        else if (value.ValueKind != JsonValueKind.String
                 || !double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            return null;
        }

        return double.IsFinite(number) && number >= 0 ? number : null;
    }

    /// <summary>
    ///     The device from CrispASR's model load line, such as <c>backend CUDA0</c> or <c>backend: CPU</c>. CrispASR
    ///     falls back to the CPU when it finds no requested GPU, and only this line says so.
    /// </summary>
    internal static CrispAsrBackend? ParseReportedBackend(string line)
    {
        var match = ReportedBackendPattern().Match(line);
        if (!match.Success)
            return null;
        var name = match.Groups["name"].Value;
        return name.StartsWith("CUDA", StringComparison.Ordinal) ? CrispAsrBackend.Cuda
            : name.StartsWith("Vulkan", StringComparison.Ordinal) ? CrispAsrBackend.Vulkan
            : CrispAsrBackend.Cpu;
    }

    [GeneratedRegex(@"^cohere(?:_v2)?:.*\bbackend:?\s+(?<name>CUDA\d*|Vulkan\d*|CPU)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ReportedBackendPattern();

    /// <summary>
    ///     A failed GPU or host allocation in the output of ggml, CrispASR's inference library. ggml recovers from a
    ///     failed pinned-memory allocation, so that line does not match.
    /// </summary>
    internal static bool IsAllocationFailure(string line) => AllocationFailurePattern().IsMatch(line);

    [GeneratedRegex(
        @"failed to allocate (?:\S+ )?buffer of size \d|cudaMalloc failed|CUDA error: out of memory|Device memory allocation of size \d+ failed|ErrorOutOf(?:Device|Host)Memory",
        RegexOptions.CultureInvariant)]
    private static partial Regex AllocationFailurePattern();

    private async Task WaitUntilReadyAsync(IPluginProcessSession session, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (session.Completion.IsCompleted)
            {
                var exit = await session.Completion.ConfigureAwait(false);
                if (IsPortTaken(_port))
                    throw new PortCollisionException();
                throw new InvalidOperationException(
                    $"CrispASR exited during startup with code {exit.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"}.{OutputTail()}");
            }

            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                if (LoopbackListenerOwner.FindListenerInode(_port) is { } inode)
                {
                    _serverPid = LoopbackListenerOwner.FindOwnerInTree(session.ProcessId, inode)
                                 ?? throw new PortCollisionException();
                    using var response = await _http.GetAsync($"{_baseUrl}/health", attempt.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.OK && !session.Completion.IsCompleted)
                        return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // Still loading.
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     A handler that checks, once connected and before any byte is sent, that the port's listener is still the
    ///     server's, so the audio and the key never reach a program that took the port after CrispASR exited. Every
    ///     request opens its own connection, so the check runs for each one.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler(Func<bool> isListenerOurs) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (context, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
                // Checked after connecting: the server never binds the port again once it lets go, so a listener it
                // holds now is the one this connection reached.
                return isListenerOurs()
                    ? new NetworkStream(socket, ownsSocket: true)
                    : throw new IOException("The CrispASR port no longer belongs to the server the plugin started.");
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    private bool IsListenerOurs() =>
        _serverPid is { } pid
        && LoopbackListenerOwner.FindListenerInode(_port) is { } inode
        && LoopbackListenerOwner.HoldsSocket(pid, inode);

    private async Task PumpOutputAsync(IPluginProcessSession session)
    {
        try
        {
            await foreach (var line in session.ReadOutputAsync().ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(line.Text))
                    continue;
                lock (_outputLock)
                {
                    if (!ReferenceEquals(_session, session))
                        return;
                    if (ParseReportedBackend(line.Text) is { } backend)
                        Volatile.Write(ref _reportedBackend, (int)backend);
                    _requestLog?.Read(line.Text);
                    _outputTail.Enqueue(line.Text.Trim());
                    while (_outputTail.Count > 40)
                        _outputTail.Dequeue();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
        {
            // The session ended.
        }
    }

    /// <summary>What CrispASR logged for one request; it handles one at a time and logs its start and end.</summary>
    private sealed class RequestLog(string fileName)
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile string? _allocationFailure;
        private bool _started;

        internal string FileName => fileName;

        internal string? AllocationFailure => _allocationFailure;

        /// <summary>Completes once CrispASR logged the end of the request.</summary>
        internal Task Ended => _ended.Task;

        internal void Read(string line)
        {
            if (!_started)
                _started = line.Contains(fileName, StringComparison.Ordinal);
            else if (_allocationFailure is null && IsAllocationFailure(line))
                _allocationFailure = line.Trim();

            // The second is the line for an exception, which can also name the failed allocation.
            if (_started && (line.StartsWith("crispasr-server: transcribed ", StringComparison.Ordinal)
                             || line.StartsWith("crispasr-server: POST ", StringComparison.Ordinal)))
                _ended.TrySetResult();
        }
    }

    private string OutputTail()
    {
        lock (_outputLock)
            return _outputTail.Count == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine, _outputTail.TakeLast(15));
    }

    private async Task<string> RunDiagnosticsAsync(string executablePath, int? device, CancellationToken ct)
    {
        // CrispASR runs the diagnostics as soon as it reads that argument, so --device comes first.
        var outcome = await _processes().RunOneShotAsync(
            new ProcessCommand(executablePath,
                device is { } index ? ["--device", index.ToString(CultureInfo.InvariantCulture), "--diagnostics"] : ["--diagnostics"],
                // The server's library path, so the probe loads the same Vulkan backend the server will.
                new Dictionary<string, string>
                {
                    ["LD_LIBRARY_PATH"] = LibraryPath(executablePath, null, Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")),
                },
                Path.GetDirectoryName(executablePath)),
            new ProcessOneShotOptions(s_diagnosticsTimeout)
            {
                MaximumStandardOutputBytes = 1_048_576,
                MaximumStandardErrorBytes = 1_048_576,
            },
            ct).ConfigureAwait(false);
        return outcome.Status switch
        {
            ProcessRunStatus.TimedOut => throw new TimeoutException(
                $"CrispASR diagnostics did not finish within {s_diagnosticsTimeout.TotalSeconds:0} seconds."),
            ProcessRunStatus.StartFailed => throw new InvalidOperationException(
                $"CrispASR diagnostics did not start: {outcome.StartError}"),
            _ => outcome.StandardOutputText + Environment.NewLine + outcome.StandardErrorText,
        };
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool IsPortTaken(int port)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return false;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return true;
        }
    }

    private sealed class PortCollisionException()
        : IOException("Another program took the CrispASR port. Load the model again.");
}
