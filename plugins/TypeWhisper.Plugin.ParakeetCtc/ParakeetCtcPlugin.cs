using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.ParakeetCtc;

public sealed partial class ParakeetCtcPlugin : IVocabularyRescorerPlugin
{
    private static readonly TimeSpan s_idleUnload = TimeSpan.FromMinutes(10);
    // Audio evaluated on each side of the candidates, so there are other words to judge the speech by.
    private const int ContextSamples = 2 * 16000;
    private readonly TimeSpan _idleUnload;
    private readonly Func<string, NemoCtcModel> _modelFactory;
    private readonly Action _trimMemory;
    private readonly Func<HttpClient, CtcModelAssets> _assetsFactory;
    private CancellationTokenSource? _idleTimer;
    private string? _modelPath;
    private NemoCtcModel? _model;
    private string? _managedDirectory;
    // Set when a failed load could not drop the model's stamp; the next activation hashes it anyway.
    private bool _rehashModel;
    private CtcTokenizer? _tokenizer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _disposed;
    private IPluginHostServices? _host;
    private readonly HttpClient _downloads;
    private readonly Lock _activationSync = new();
    private CancellationTokenSource? _activation;
    private Task _activationCallbacks = Task.CompletedTask;

    public ParakeetCtcPlugin()
        : this(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }) { }

    internal ParakeetCtcPlugin(
        HttpClient downloads,
        TimeSpan? idleUnload = null,
        Func<string, NemoCtcModel>? modelFactory = null,
        Func<HttpClient, CtcModelAssets>? assetsFactory = null,
        Action? trimMemory = null
    )
    {
        _downloads = downloads;
        _idleUnload = idleUnload ?? s_idleUnload;
        _trimMemory = trimMemory ?? TrimMemory;
        _modelFactory = modelFactory ?? (path => new NemoCtcModel(path));
        _assetsFactory = assetsFactory ?? (http => new CtcModelAssets(http));
    }

    public string PluginId => "com.typewhisper.parakeet-ctc";
    public string PluginName => "Parakeet CTC Vocabulary";
    public string PluginVersion => PluginBuildInfo.Version;
    public bool IsReady => !_disposed && _tokenizer is not null && _modelPath is not null;

    public Task ActivateAsync(IPluginHostServices host) =>
        ActivateAsync(host, CancellationToken.None);

    // ReSharper disable once MemberCanBePrivate.Global -- upstream public API kept for hosts that cancel activation.
    public async Task ActivateAsync(IPluginHostServices host, CancellationToken cancellationToken)
    {
        // Read before taking the gate: only SetUpAsync releases it.
        var atStartup = host.IsStartupActivation;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var activation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_activationSync)
            _activation = activation;
        // A download at app start would hold up every other plugin.
        if (atStartup)
            _ = Task.Run(() => SetUpInBackgroundAsync(host, activation), CancellationToken.None);
        else
            await SetUpAsync(host, activation).ConfigureAwait(false);
    }

    // The plugin stays on after a failure; the next app start or switching it off and on retries.
    private async Task SetUpInBackgroundAsync(
        IPluginHostServices host,
        CancellationTokenSource activation
    )
    {
        var cancellation = activation.Token;
        try
        {
            await SetUpAsync(host, activation).ConfigureAwait(false);
        }
        catch (Exception) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            host.Log(PluginLogLevel.Error, ex.Message);
        }
    }

    // Takes over the gate and the activation from the caller.
    private async Task SetUpAsync(IPluginHostServices host, CancellationTokenSource activation)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsReady)
                return;
            var custom = host.GetSetting<string>("ModelDirectory");
            var directory = custom ?? Path.Join(host.PluginAssetDirectory, "model");
            if (custom is null)
            {
                await _assetsFactory(_downloads)
                    .EnsureAsync(
                        directory,
                        activation.Token,
                        message => host.Log(PluginLogLevel.Info, message),
                        ignoreStamps: _rehashModel
                    )
                    .ConfigureAwait(false);
                _rehashModel = false;
            }
            activation.Token.ThrowIfCancellationRequested();
            var tokenizer = new CtcTokenizer(Path.Join(directory, "tokens.txt"));
            var modelPath = Path.Join(directory, "model.int8.onnx");
            if (!File.Exists(modelPath))
                throw new FileNotFoundException("CTC model file is missing.", modelPath);
            activation.Token.ThrowIfCancellationRequested();
            _tokenizer = tokenizer;
            _modelPath = modelPath;
            _managedDirectory = custom is null ? directory : null;
            _host = host;
        }
        finally
        {
            Task callbacks;
            lock (_activationSync)
            {
                _activation = null;
                callbacks = _activationCallbacks;
                _activationCallbacks = Task.CompletedTask;
            }
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            finally
            {
                activation.Dispose();
                _gate.Release();
            }
        }
        host.NotifyCapabilitiesChanged();
    }

    public async Task<VocabularyRescoreResult> RescoreAsync(
        VocabularyRescoreRequest request,
        CancellationToken cancellationToken
    )
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var ready = IsReady;
        var host = _host;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ready)
                throw new InvalidOperationException("CTC assets are not ready.");
            CancelIdleTimer();
            if (request.SampleRate != 16000)
                throw new NotSupportedException("CTC requires 16 kHz mono PCM.");
            await LoadModelAsync(cancellationToken).ConfigureAwait(false);
            var result = await Task.Run(
                    () => Rescore(request, cancellationToken),
                    cancellationToken
                )
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (_model is not null && !_disposed)
                ResetIdleTimer();
            // A failed load withdrew the capability; the host learns outside the gate as in activation.
            var withdrawn = ready && _modelPath is null && !_disposed;
            _gate.Release();
            if (withdrawn)
                host?.NotifyCapabilitiesChanged();
        }
    }

    private async Task LoadModelAsync(CancellationToken cancellation)
    {
        if (_model is not null)
            return;
        var timer = Stopwatch.StartNew();
        NemoCtcModel? model = null;
        try
        {
            // The model storage may have moved since activation.
            if (_managedDirectory is not null && !File.Exists(_modelPath))
            {
                _managedDirectory = Path.Join(_host!.PluginAssetDirectory, "model");
                _modelPath = Path.Join(_managedDirectory, "model.int8.onnx");
            }
            // A session that finished loading stays for the next request even when this one was
            // cancelled meanwhile; the host's rescoring timeout would otherwise repeat the cold
            // load on every call.
            model = await Task.Run(() => _modelFactory(_modelPath!), cancellation)
                .ConfigureAwait(false);
            if (
                model.Metadata.GetValueOrDefault("subsampling_factor")
                    != NemoCtcModel.Subsampling.ToString()
                || model.Metadata.GetValueOrDefault("normalize_type") != "per_feature"
                || _tokenizer!.BlankId != 1024
            )
                throw new NotSupportedException(
                    "Expected the Parakeet 110M CTC export and matching tokens."
                );
        }
        catch (Exception ex)
        {
            model?.Dispose();
            if (ex is OperationCanceledException)
                throw;
            // A missing or incompatible model never recovers on its own; stay unavailable so
            // the host falls back to text boosting until the plugin is re-enabled.
            _modelPath = null;
            _host?.Log(PluginLogLevel.Error, "CTC model failed to load: " + ex.Message);
            // So re-enabling re-hashes the downloaded model and repairs it if it changed.
            // ReSharper disable once InvertIf -- inverting would need a second rethrow ahead of the one below.
            if (_managedDirectory is { } managed)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                _rehashModel = !await CtcModelAssets
                    .ForgetStampsAsync(managed, timeout.Token)
                    .ConfigureAwait(false);
            }
            throw;
        }
        _model = model;
        _host?.Log(PluginLogLevel.Info, $"CTC model loaded in {timer.ElapsedMilliseconds} ms");
    }

    // LibraryImport requires unsafe blocks for this plugin even for a single integer argument.
#pragma warning disable SYSLIB1054
    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);
#pragma warning restore SYSLIB1054

    private static void TrimMemory()
    {
        if (OperatingSystem.IsLinux())
            _ = MallocTrim(0);
    }

    // Both callers hold _gate. glibc can retain the ONNX session's freed pages in
    // several thread arenas. Only pay for a process-wide trim on actual unload.
    private void UnloadModel()
    {
        if (_model is null)
            return;

        _model.Dispose();
        _model = null;
        try
        {
            _trimMemory();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            // Other C libraries may not provide the glibc extension.
        }
    }

    private void CancelIdleTimer()
    {
        _idleTimer?.Cancel();
        _idleTimer?.Dispose();
        _idleTimer = null;
    }

    private void ResetIdleTimer()
    {
        CancelIdleTimer();
        _idleTimer = new CancellationTokenSource();
        _ = UnloadWhenIdleAsync(_idleTimer.Token);
    }

    private async Task UnloadWhenIdleAsync(CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(_idleUnload, cancellation).ConfigureAwait(false);
            await _gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                // A request may have reset the timer while this callback waited for the gate.
                cancellation.ThrowIfCancellationRequested();
                UnloadModel();
                CancelIdleTimer();
                _host?.Log(PluginLogLevel.Info, "CTC model unloaded after idle");
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private VocabularyRescoreResult Rescore(
        VocabularyRescoreRequest request,
        CancellationToken cancellation
    )
    {
        Trace("plugin-enter");
        if (
            request.Audio.Length < 400
            || request.Terms.Count == 0
            || request.TokenTimings.Count == 0
        )
            return Skip("missing-input");
        var duration = request.Audio.Length / 16000d;
        var aligned = new List<(int Start, int End, double From, double To)>();
        var cursor = 0;
        foreach (var timing in request.TokenTimings)
        {
            if (
                !double.IsFinite(timing.StartSeconds)
                || !double.IsFinite(timing.EndSeconds)
                || timing.StartSeconds < 0
                || timing.EndSeconds <= timing.StartSeconds
                || timing.EndSeconds > duration
            )
                return Skip(
                    $"invalid-timing index={aligned.Count} start={timing.StartSeconds:R} end={timing.EndSeconds:R} duration={duration:R}"
                );
            var token = timing.Text.Replace('▁', ' ').Trim();
            if (token.Length == 0)
                continue;
            var position = request.Text.IndexOf(token, cursor, StringComparison.OrdinalIgnoreCase);
            if (position < 0)
                return Skip($"token-text-alignment index={aligned.Count} cursor={cursor}");
            aligned.Add(
                (position, position + token.Length, timing.StartSeconds, timing.EndSeconds)
            );
            cursor = position + token.Length;
        }
        var (candidates, similarityRejected, timingRejected, bestSimilarity) = FindCandidates(
            request.Text,
            aligned,
            request.Terms,
            cancellation
        );
        var proposals =
            new List<(int Start, int Length, string Term, double Similarity, double Score)>();
        Trace(
            $"candidates count={candidates.Count} similarityRejected={similarityRejected} timingRejected={timingRejected} bestSimilarity={bestSimilarity:R} termLimit=256 candidateLimit=64"
        );
        var words = TimedWords(request.Text, aligned);
        var ordered = candidates.OrderBy(c => c.From).Take(64).ToArray();
        // Cache one bounded emission window at a time; long recordings do not
        // allocate an unbounded [time, vocabulary] matrix.
        int cachedStart = -1,
            cachedEnd = -1;
        CtcEmission? emission = null;
        var followsSpeech = false;
        foreach (var candidate in ordered)
        {
            cancellation.ThrowIfCancellationRequested();
            var start = Math.Max(0, (int)((candidate.From - .5) * 16000));
            var end = Math.Min(
                request.Audio.Length,
                (int)Math.Ceiling((candidate.To + .5) * 16000)
            );
            if (end - start is < 400 or > 16000 * 30)
            {
                Trace($"candidate-skipped start={candidate.Start} reason=audio-window");
                continue;
            }
            if (start < cachedStart || end > cachedEnd || emission is null)
            {
                cachedStart = Math.Max(
                    0,
                    Math.Max((int)(candidate.From * 16000) - ContextSamples, end - 16000 * 30)
                );
                // Stop after the last candidate that fits, so a later one doesn't change this one's context.
                var limit = cachedStart + 16000 * 30;
                var lastTo = ordered
                    .Where(c =>
                        c.From >= candidate.From
                        && Math.Min(request.Audio.Length, (c.To + .5) * 16000) <= limit
                    )
                    .Max(c => c.To);
                cachedEnd = (int)Math.Min(
                    Math.Min(request.Audio.Length, limit),
                    lastTo * 16000 + ContextSamples
                );
                emission = _model!.Evaluate(
                    request.Audio.Slice(cachedStart, cachedEnd - cachedStart),
                    cancellation
                );
                var wordScores = words
                    .Where(w => w.From * 16000 >= cachedStart && w.To * 16000 <= cachedEnd)
                    .Select(w => ScoreIn(emission, w.From, w.To, w.Text, false))
                    .Where(double.IsFinite)
                    .ToArray();
                followsSpeech = CtcBiasPolicy.FollowsSpeech(wordScores);
                Trace($"window start={cachedStart} end={cachedEnd} words={wordScores.Length} followsSpeech={followsSpeech}");
            }
            var preferred = ScoreIn(emission, candidate.From, candidate.To, candidate.Term, true);
            var original = ScoreIn(emission, candidate.From, candidate.To, candidate.Original, false);
            var accepted = CtcBiasPolicy.Accept(
                original,
                preferred,
                candidate.Similarity,
                candidate.MatchingLetters,
                followsSpeech
            );
            Trace(
                $"candidate start={candidate.Start} length={candidate.Length} originalScore={original:R} preferredScore={preferred:R} similarity={candidate.Similarity:R} matchingLetters={candidate.MatchingLetters} accepted={accepted}"
            );
            if (accepted)
                proposals.Add(
                    (
                        candidate.Start,
                        candidate.Length,
                        candidate.Term,
                        candidate.Similarity,
                        preferred - original
                    )
                );
        }
        var selected = SelectReplacements(proposals);
        Trace($"plugin-finish replacements={selected.Count}");
        return new VocabularyRescoreResult(request.RecordingId, selected);
        // The words' own times plus half a second on each side, in frames of the cached window.
        double ScoreIn(CtcEmission window, double from, double to, string value, bool variants) =>
            Score(
                window,
                (int)((Math.Max(0, from - .5) - cachedStart / 16000d) / window.FrameSeconds),
                (int)Math.Ceiling((to + .5 - cachedStart / 16000d) / window.FrameSeconds),
                value,
                variants,
                cancellation
            );
        void Trace(string message) =>
            _host?.Log(PluginLogLevel.Info, $"{request.RecordingId} {message}");
        VocabularyRescoreResult Skip(string reason)
        {
            Trace("plugin-skipped reason=" + reason);
            return new VocabularyRescoreResult(request.RecordingId, []);
        }
    }

    private double Score(
        CtcEmission emission,
        int from,
        int to,
        string value,
        bool variants,
        CancellationToken cancellation
    )
    {
        // Hyphens separate spoken words but are absent from the model's BPE vocabulary.
        if (variants)
            value = SpokenForm(value);
        var encodings = variants
            ? new[] { _tokenizer!.Encode(value), _tokenizer!.Encode(value, false) }
            : new[] { _tokenizer!.Encode(value) };
        return encodings.Max(tokens =>
            CtcVocabularyScorer.Score(emission, tokens, _tokenizer!.BlankId, from, to, cancellation)
        );
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+(?:['’-][\p{L}\p{N}]+)*")]
    private static partial Regex WordRegex();

    // Both lists are in text order, so one pass finds each word's tokens.
    private static List<(string Text, double From, double To)> TimedWords(
        string text,
        List<(int Start, int End, double From, double To)> aligned
    )
    {
        var words = new List<(string, double, double)>();
        var first = 0;
        foreach (Match word in WordRegex().Matches(text))
        {
            var end = word.Index + word.Length;
            while (first < aligned.Count && aligned[first].End <= word.Index)
                first++;
            var last = first;
            while (last < aligned.Count && aligned[last].Start < end)
                last++;
            if (last > first)
                words.Add((word.Value, aligned[first].From, aligned[last - 1].To));
        }
        return words;
    }

    internal static string SpokenForm(string value) =>
        value.Replace('-', ' ').Replace('–', ' ').Replace('—', ' ');

    // Check the complete transcript. A scoring window can cover only "Node" in "Node.js",
    // or be proposed for a different term such as "Nuxt.js" when "Next.js" was already right.
    internal static IEnumerable<int> ExactTermStarts(string text, string term)
    {
        for (var from = 0; from < text.Length; )
        {
            var index = text.IndexOf(term, from, StringComparison.Ordinal);
            if (index < 0)
                yield break;

            var end = index + term.Length;
            if ((index == 0 || !IsWordCharacter(text[index - 1]))
                && (end == text.Length || !IsWordCharacter(text[end])))
                yield return index;

            from = index + 1;
        }
    }

    // As WordRegex: IsLetterOrDigit would leave out other numbers, such as "²".
    private static bool IsWordCharacter(char c) => char.IsLetter(c) || char.IsNumber(c);

    internal static IReadOnlyList<VocabularyReplacement> SelectReplacements(
        IReadOnlyList<(
            int Start,
            int Length,
            string Term,
            double Similarity,
            double Score
        )> proposals
    )
    {
        var selected = new List<VocabularyReplacement>();
        // The span whose text is closest to the term is the one the term replaces; the
        // acoustic margin only breaks ties.
        foreach (
            var proposal in proposals
                .OrderByDescending(p => p.Similarity)
                .ThenByDescending(p => p.Score)
        )
            if (
                !selected.Any(p =>
                    p.Start < proposal.Start + proposal.Length
                    && proposal.Start < p.Start + p.Length
                )
            )
                selected.Add(
                    new VocabularyReplacement(
                        proposal.Start,
                        proposal.Length,
                        proposal.Term,
                        proposal.Score
                    )
                );
        return selected.OrderBy(p => p.Start).ToArray();
    }

    internal readonly record struct Candidate(
        int Start,
        int Length,
        string Term,
        string Original,
        double From,
        double To,
        double Similarity,
        int MatchingLetters
    );

    private readonly record struct Window(int Start, int End, string Original, string Letters);

    internal static (
        List<Candidate> Candidates,
        int SimilarityRejected,
        int TimingRejected,
        double BestSimilarity
    ) FindCandidates(
        string text,
        IReadOnlyList<(int Start, int End, double From, double To)> aligned,
        IReadOnlyList<VocabularyTermHint> terms,
        CancellationToken cancellation
    )
    {
        var active = terms.Take(256).DistinctBy(term => term.Text, StringComparer.Ordinal)
            .Where(term => !string.IsNullOrWhiteSpace(term.Text) && term.Text.Length <= 160
                && term.MinimumSimilarity is null or >= 0 and <= 1)
            .ToList();
        var protectedText = new bool[text.Length];
        foreach (var term in active)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var start in ExactTermStarts(text, term.Text))
                protectedText.AsSpan(start, term.Text.Length).Fill(true);
        }

        // Every term is compared with the same windows, so they are built once.
        var words = WordRegex().Matches(text);
        var windows = new List<Window>(words.Count * 3);
        for (var first = 0; first < words.Count; first++)
        for (var count = 1; count <= 3 && first + count <= words.Count; count++)
        {
            var start = words[first].Index;
            var end = words[first + count - 1].Index + words[first + count - 1].Length;
            var original = text[start..end];
            windows.Add(new Window(start, end, original, LettersOf(original)));
        }
        var candidates = new List<Candidate>();
        var similarityRejected = 0;
        var timingRejected = 0;
        double bestSimilarity = 0;
        foreach (var term in active)
        {
            cancellation.ThrowIfCancellationRequested();
            var threshold =
                term.MinimumSimilarity ?? CtcBiasPolicy.MinimumSimilarity(Math.Min(terms.Count, 256));
            var termLetters = LettersOf(term.Text);
            var row = new int[termLetters.Length + 1];
            foreach (var (start, end, original, letters) in windows)
            {
                // Edit distance is at least the length difference, so a window that can't reach the
                // threshold (or raise the best similarity) even then skips the distance.
                if (
                    letters.Length is > 0 and <= 160
                    && termLetters.Length > 0
                    && 1
                        - Math.Abs(letters.Length - termLetters.Length)
                            / (double)Math.Max(letters.Length, termLetters.Length)
                        is var bound
                    && (float)bound < threshold
                    && bound <= bestSimilarity
                )
                {
                    similarityRejected++;
                    continue;
                }
                var similarity = EditSimilarity(letters, termLetters, row);
                bestSimilarity = Math.Max(bestSimilarity, similarity);
                // Compare at the threshold's float precision: .60f promoted to double sits
                // just above 0.6 and would reject a window at exactly the minimum.
                if ((float)similarity < threshold || protectedText.AsSpan(start, end - start).Contains(true))
                {
                    similarityRejected++;
                    continue;
                }
                var times = aligned.Where(t => t.Start < end && t.End > start).ToArray();
                if (times.Length == 0 || times[0].Start > start || times[^1].End < end)
                {
                    timingRejected++;
                    continue;
                }
                candidates.Add(
                    new Candidate(
                        start,
                        end - start,
                        term.Text,
                        original,
                        times[0].From,
                        times[^1].To,
                        similarity,
                        (int)Math.Round(similarity * Math.Max(letters.Length, termLetters.Length))
                    )
                );
            }
        }
        return (candidates, similarityRejected, timingRejected, bestSimilarity);
    }

    private static string LettersOf(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    // Edit similarity of two LettersOf() strings; row is reused and must hold b.Length + 1 values.
    private static double EditSimilarity(string a, string b, int[] row)
    {
        if (a.Length == 0 || b.Length == 0 || a.Length > 160)
            return 0;
        for (var j = 0; j <= b.Length; j++)
            row[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var previous = row[j];
                row[j] = Math.Min(
                    Math.Min(row[j] + 1, row[j - 1] + 1),
                    diagonal + (a[i - 1] == b[j - 1] ? 0 : 1)
                );
                diagonal = previous;
            }
        }
        return 1 - row[^1] / (double)Math.Max(a.Length, b.Length);
    }

    public async Task DeactivateAsync()
    {
        lock (_activationSync)
            if (_activation is { IsCancellationRequested: false } activation)
                _activationCallbacks = ObserveCancellationAsync(activation.CancelAsync());
        // Dispose blocks on this method; resuming on the caller's context would deadlock
        // a UI thread while activation or rescoring still holds the gate.
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CancelIdleTimer();
            UnloadModel();
            _modelPath = null;
            _tokenizer = null;
            _host = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task ObserveCancellationAsync(Task cancellation)
    {
        try
        {
            await cancellation.ConfigureAwait(false);
        }
        catch (AggregateException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        DeactivateAsync().GetAwaiter().GetResult();
        _downloads.Dispose();
    }
}
