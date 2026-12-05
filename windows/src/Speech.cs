using Windows.Media.SpeechRecognition;
using WinLanguage = Windows.Globalization.Language;

namespace Jarvis
{
    static class SpeechText
    {
        const int SPERR_PRIVACY = unchecked((int)0x80045509);   // "Online speech recognition" privacy setting is off

        public static string Explain(Exception e)
        {
            if (e is UnauthorizedAccessException || e.HResult == unchecked((int)0x80070005)) return "permission";
            if (e.HResult == SPERR_PRIVACY) return "Turn on Online speech recognition (Settings > Privacy & security > Speech)";
            return e.Message;
        }

        public static string Status(SpeechRecognitionResultStatus s) => s switch
        {
            SpeechRecognitionResultStatus.MicrophoneUnavailable => "No microphone available",
            SpeechRecognitionResultStatus.NetworkFailure => "Windows speech needs the network for dictation",
            SpeechRecognitionResultStatus.TopicLanguageNotSupported => "This speech language isn't installed",
            SpeechRecognitionResultStatus.AudioQualityFailure => "Audio quality too poor",
            SpeechRecognitionResultStatus.PauseLimitExceeded => "Paused too long",
            _ => "Speech recognition: " + s,
        };

        /// <summary>A recognizer for the asked language if Windows has it, else one in the same language family, else the system one.</summary>
        public static SpeechRecognizer Create(string lang)
        {
            if (!string.IsNullOrWhiteSpace(lang))
            {
                try
                {
                    var langs = SpeechRecognizer.SupportedTopicLanguages.ToList();
                    var exact = langs.FirstOrDefault(l => l.LanguageTag.Equals(lang, StringComparison.OrdinalIgnoreCase));
                    if (exact != null) return new SpeechRecognizer(exact);
                    var sys = SpeechRecognizer.SystemSpeechLanguage;
                    var fam = lang.Split('-')[0];
                    if (sys != null && sys.LanguageTag.StartsWith(fam, StringComparison.OrdinalIgnoreCase)) return new SpeechRecognizer(sys);
                    var same = langs.FirstOrDefault(l => l.LanguageTag.StartsWith(fam + "-", StringComparison.OrdinalIgnoreCase));
                    if (same != null) return new SpeechRecognizer(same);
                }
                catch (Exception e) { Log.Write("speech language: " + e.Message); }
            }
            return new SpeechRecognizer();
        }
    }

    /// <summary>
    /// listen.start / listen.stop: Windows dictation in a continuous session. Hypotheses go to the page as partials,
    /// results as finals. In continuous mode the session restarts itself until listen.stop.
    /// </summary>
    sealed class Listener
    {
        readonly Action<object> emit;        // called from any thread
        readonly Action<Action> ui;
        SpeechRecognizer rec;
        int gen;
        bool continuous;
        public bool Active => rec != null;
        /// <summary>Raised on the UI thread after speech_end.</summary>
        public event Action Ended;

        public Listener(Action<object> emit, Action<Action> ui) { this.emit = emit; this.ui = ui; }

        public async Task Start(string lang, bool cont)
        {
            await Stop(silent: true);
            int g = ++gen;
            continuous = cont;
            SpeechRecognizer r;
            try
            {
                r = SpeechText.Create(lang);
                r.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
                var c = await r.CompileConstraintsAsync();
                if (c.Status != SpeechRecognitionResultStatus.Success) { r.Dispose(); throw new ActionError(SpeechText.Status(c.Status)); }
            }
            catch (ActionError) { throw; }
            catch (Exception e) { throw new ActionError(SpeechText.Explain(e)); }
            if (g != gen) { r.Dispose(); return; }

            r.Timeouts.EndSilenceTimeout = TimeSpan.FromMilliseconds(800);
            r.ContinuousRecognitionSession.AutoStopSilenceTimeout = cont ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(8);
            r.HypothesisGenerated += (_, e) =>
            {
                if (g == gen && !string.IsNullOrWhiteSpace(e.Hypothesis?.Text))
                    emit(new { @event = "speech", text = e.Hypothesis.Text, final = false });
            };
            r.ContinuousRecognitionSession.ResultGenerated += (_, e) =>
            {
                if (g != gen) return;
                var res = e.Result;
                if (res.Status != SpeechRecognitionResultStatus.Success || res.Confidence == SpeechRecognitionConfidence.Rejected || string.IsNullOrWhiteSpace(res.Text)) return;
                emit(new { @event = "speech", text = res.Text, final = true });
                if (!continuous) ui(() => End(g, null));
            };
            r.ContinuousRecognitionSession.Completed += (_, e) =>
            {
                var status = e.Status;
                ui(async () =>
                {
                    if (g != gen) return;
                    bool normal = status == SpeechRecognitionResultStatus.Success || status == SpeechRecognitionResultStatus.TimeoutExceeded || status == SpeechRecognitionResultStatus.UserCanceled;
                    if (continuous && normal)
                    {
                        try { await r.ContinuousRecognitionSession.StartAsync(); return; }
                        catch (Exception ex) { await End(g, SpeechText.Explain(ex)); return; }
                    }
                    await End(g, normal ? null : SpeechText.Status(status));
                });
            };
            rec = r;
            try { await r.ContinuousRecognitionSession.StartAsync(); }
            catch (Exception e)
            {
                if (rec == r) { rec = null; gen++; }
                try { r.Dispose(); } catch { }
                throw new ActionError(SpeechText.Explain(e));
            }
        }

        public Task Stop() => Stop(false);

        async Task Stop(bool silent)
        {
            if (rec == null) return;
            if (silent) { var r = rec; rec = null; gen++; await Close(r); return; }
            await End(gen, null);
        }

        async Task End(int g, string error)
        {
            if (g != gen || rec == null) return;
            gen++;
            var r = rec; rec = null;
            await Close(r);
            if (error != null) emit(new { @event = "speech_error", error });
            emit(new { @event = "speech_end" });
            Ended?.Invoke();
        }

        static async Task Close(SpeechRecognizer r)
        {
            try { await r.ContinuousRecognitionSession.CancelAsync(); } catch { }
            try { r.Dispose(); } catch { }
        }
    }

}
