# Privacy Policy

TypeWhisper does not collect telemetry or analytics by default.

## Update check

TypeWhisper asks GitHub once a day for the list of its releases, to tell you when a new version is out. If a check fails, it tries again after an hour. The request names the app ("TypeWhisper-Linux") and contains no ID, app version, language or other data about you. Like any HTTPS service, GitHub sees the connection's IP address.

The daily check is on by default. Turn it off with About → "Check for new versions daily"; it stops immediately. After that, TypeWhisper contacts GitHub for updates only when you choose "Check for Updates".

## Optional crash and performance reports

Crash and performance reporting is off by default. It is enabled only via Advanced → Data → "Send anonymous crash and performance reports". Reports are sent to a Sentry project owned by Excel on the Web. Sentry is a hosted service of Functional Software, Inc. d/b/a Sentry (sentry.io, US region), which receives and stores the reports on Excel on the Web's behalf.

When enabled, reports include:

- App version and install kind.
- OS name/version and CPU architecture, memory size, .NET runtime version, and GPU vendor/model.
- Engine and model names, recording mode, cleanup level, whether a profile was applied (yes/no only), and the detected or configured language.
- How the text was delivered (paste, typing, clipboard, or an action) and whether delivery succeeded.
- Error type, stack trace (file names and line numbers of TypeWhisper's own code), HTTP status or socket error codes where applicable. Error message text is never sent.
- Timings of dictation stages and app startup.
- Audio length in seconds and transcript character count.

Reports never include:

- Audio, transcripts, prompts, or clipboard contents.
- Window titles or URLs, or target app names.
- API keys or tokens.
- Usernames, home paths, machine name, or e-mail addresses. Reports carry no IP-address field and the SDK's automatic IP capture is disabled; like any HTTPS service, Sentry's servers still see the connection's source address, and IP storage is turned off in the project.
- Any persistent install or user identifier.

No data is written to disk for this feature. Turning the switch off stops reporting immediately.

## Optional local diagnostic log

The local diagnostic log is off by default and is a separate choice from crash reporting. It is enabled via Advanced → Data → "Keep a local diagnostic log" and writes `Logs/diagnostics.jsonl` under the TypeWhisper data directory (readable only by your user). It is never sent anywhere; you can export it to attach to a support request.

It records event names (for example the start and end of a dictation and of its recording, transcription and insertion steps), a random ID linking the steps of one dictation, timings, the outcome of each step, and the same engine, model, mode, cleanup level, language and app/OS version values as the crash reports above, plus error types, method names from the stack and HTTP status or socket error codes. Every value is checked against a fixed list of allowed fields and formats when it is written, pruned and exported, so audio, transcripts, prompts, clipboard contents, window titles, file names or paths, API keys and error message text are never written. Entries older than the chosen retention period (1, 3, 7, 14 or 30 days; 7 by default) are deleted, the file is capped at 2 MB, and settings backups do not include it. Turning the log off or choosing "Delete log" deletes the file.

## Support report

About → Support Report → "Export Report" saves a JSON file describing the app's current state, to attach to a support request. It is written only to the location you choose and is never sent anywhere.

It contains the app version and install kind, kernel and distribution versions, CPU architecture, .NET runtime, locale, UTC offset and process memory; the desktop session type; the selected engine and model, their readiness and acceleration; whether the local API is enabled and running and its port; microphones numbered within the report, with default, selected and channel-count flags; installed plugins with their version, enabled and active state and each role's readiness; per-profile and per-prompt metadata (counts of app and website rules, style, language, task, engine, model, provider and memory source IDs, and whether a hotkey or prompt is set); behavior settings such as recording mode, cleanup level and retention; counts of history records, dictionary entries, snippets and error-log entries; and the entries of the local diagnostic log described above, only while that log is on.

It never contains audio, transcripts, prompt or snippet text, dictionary entries, profile or prompt names, app or website rules, hotkeys, microphone names or hardware IDs, file paths, API keys or tokens, or error messages. Identifiers that could be a path, URL or free text, including model IDs with a slash, are replaced with `[omitted]`, as are model IDs of user-controlled endpoints (for example an OpenAI-compatible server, whose model names you or your server choose) and of third-party plugins. A section that cannot be read is left out and listed by name with only its error type and code.

Local transcription and text processing run on the user's device.

Audio, transcripts, prompts, or API keys leave the device only when the user explicitly configures and uses a cloud provider or integration.

When Soniox transcribes a recording, the audio is uploaded to your Soniox account. TypeWhisper deletes the uploaded file and the transcription there afterwards. If you cancel, it does this too, also while the transcription is still being created. This is best effort, as described below. Soniox itself deletes stored files and transcriptions after 30 days.

When Gladia transcribes a recording, your Gladia account stores the audio and the text. It does the same for each live dictation, so a dictation whose live text fails and that is then transcribed from the recording is stored twice. TypeWhisper deletes both in the background when it is done with them, also after a cancel or an error. By default, Gladia itself keeps audio and text for 1 year on the free plan and for 3 weeks on paid plans, and some metadata for a year on all plans. Enterprise customers can arrange different periods with Gladia.

When AssemblyAI or Speechmatics transcribes a recording as a job, your account there stores the audio and the transcript. Speechmatics does this for every recording that is not transcribed live. AssemblyAI does it in Async mode, and in Live and Sync mode whenever the recording needs a job, for example with Universal-2 or speaker labels, with automatic language detection (unless the dictation is streamed live), or after a failed Sync request. TypeWhisper deletes each job in the background when it is done with it, also after a cancel or an error. For an AssemblyAI job that is still running, it waits a few minutes for the job to end first, unless you quit TypeWhisper or turn the plugin off.

All of this is best effort. TypeWhisper tries for up to 30 minutes and does not continue after a restart, so recordings and transcripts can stay in your account with any of these services if:

- you quit TypeWhisper while the service is still working on the recording or before the deletion is done, or TypeWhisper crashes or is forced to quit,
- you update or remove the plugin before the deletion is done,
- you are offline, or the service is unavailable or cannot delete the job yet, for more than 30 minutes,
- the service refuses the deletion outright, in which case TypeWhisper does not try again,
- you cancel while a recording is being uploaded or a job is being created, and the service has received the recording but its answer comes too late or not at all,
- the recording was uploaded but the service then refused to create the job (AssemblyAI and Gladia), or
- the service no longer accepts the API key.

Speechmatics itself deletes jobs after 7 days. AssemblyAI deletes uploaded audio after 24 to 48 hours and, by its own description, is moving to deleting transcripts after 30 days. AssemblyAI keeps some metadata for logs and billing, and may use recordings to train its models unless you opt out in your AssemblyAI account, which needs a paid plan.

Local history and settings are stored on the user's machine under `~/.local/share/TypeWhisper` and can be deleted by the user. Deleting a settings file is not enough on its own: the app keeps a last-known-good copy alongside it (`settings.json.bak`) and quarantines unparsable copies as `settings.json.broken-*`, retired undecryptable provider secrets are preserved as ciphertext in `retired-provider-secrets.quarantine.json`, and settings backup archives created from the app retain their own copies. Remove those sidecars too, along with any backup archives, to leave nothing recoverable.

History search keeps a full-text index of the history in `HistorySearch/index.sqlite` under the same folder, in a folder only the user can open. It is built from History and follows it: deleted entries are removed from the index and their text overwritten in the file, clearing History deletes the index, and "Delete all data" removes it. Exports and settings backups leave it out, because TypeWhisper builds it again from History.

Recorder recordings are stored in `Audio/recording-*.wav`, each with its transcript in a `.txt` file beside it, until you delete them. While a recording runs, its audio is also written about once a second to `Audio/recording-*.wav.partial`, which only your user account can read. Stopping the recording or closing TypeWhisper turns that file into the saved recording. If TypeWhisper crashes, the file stays and the next start saves it as a recording. If the recording cannot be saved, its audio also stays in memory until you save it, save it somewhere else or discard it, or until TypeWhisper closes. Discarding it also removes the file. Saving it somewhere else tries to remove the file as well, but that can fail, for example on a disk that has become read-only; the file then stays, and TypeWhisper tries to save it as a recording at the next start. Data exports leave partial files out; deleting all data removes them.

Dictation captures are stored in `Audio/dictation-*.wav` under the TypeWhisper data directory for recovery from History. The default retention is 30 days; expired captures and captures without a history record are removed at startup and shutdown. Deleting history also deletes its audio. Set “Keep dictation recordings for recovery (days)” to `-1` to delete captures when the app closes (and at the next startup). Include these WAV files when removing local dictation data.

While a dictation is being processed, `Audio/dictation-*.wav.pending` holds the details of its History entry (time, app name, window title, website address, profile, speech model), but none of the dictated text. It is deleted when the dictation ends. If TypeWhisper is closed or crashes first, the next start uses it to list the dictation in History as failed, with its recording. The file is not created when “Save transcriptions to history” is off, History is kept only until the app closes, or the recovery limit is `-1`; if you change to one of these settings, leftovers are deleted when the app closes or starts.

If the History file is damaged or cannot be read, captures that may belong to its entries, and captures whose own entry could not be saved (marked read-only), are kept until they are older than this recovery limit or your History retention, whichever is shorter. With “Until app closes” they are removed when the app closes. A damaged History file is kept as `Data/history.json.broken-*` until you remove it; **Delete all data** removes it too.
