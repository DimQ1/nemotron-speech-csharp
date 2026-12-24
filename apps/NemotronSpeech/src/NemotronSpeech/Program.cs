// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Microsoft.ML.OnnxRuntime;
using NemotronSpeech;
using SpeechLib;
using SpeechLib.Decorators;
using SpeechLib.GigaAm;
using SpeechLib.LiteRT;
using SpeechLib.LiteRT.Native;
using SpeechLib.Models;
using SpeechLib.Nemotron;
using SpeechLib.ParakeetTdt;
using SpeechLib.Providers;
using SpeechLib.Translation;

namespace NemotronSpeech;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] is "--help" or "-h" or "-?")
            {
                Console.WriteLine(AppOptions.Usage);
                return 0;
            }

            var opts = AppOptions.Parse(args);

            // Show available providers and active EP
            var availableProviders = OrtEnv.Instance().GetAvailableProviders();
            Console.WriteLine($"  EP requested: {opts.ExecutionProvider}");
            Console.WriteLine($"  Available:    {string.Join(", ", availableProviders)}");

            var langId = LanguageMapper.Resolve(opts.LanguageArg);
            if (langId is not null)
                Console.WriteLine($"  Language: {opts.LanguageArg} -> lang_id={langId}");

            // The model folder selects the engine: a Parakeet TDT or GigaAM-Multilingual ONNX export (config.json)
            // streams through its own recognizer, anything else is a Nemotron model.
            using IStreamingSpeechRecognizer session = ParakeetTdtRecognizer.IsParakeetTdtModel(opts.ModelPath)
                ? CreateParakeet(opts)
                : GigaAmRecognizer.IsGigaAmModel(opts.ModelPath)
                    ? CreateGigaAm(opts)
                    : CreateNemotron(opts);

            // Wrap with decorators for metrics and logging
            using ITextTranslator? translator = CreateTranslator(opts);
            LiveTranslationCoordinator? coordinator = translator is not null
                ? new LiveTranslationCoordinator(translator, opts.TargetLanguage!)
                : null;

            IStreamingSpeechRecognizer recognizer = session;
            recognizer = new MetricsRecognizerDecorator(recognizer, session.GetType().Name);
            recognizer = new LoggingRecognizerDecorator(
                recognizer,
                coordinator is not null ? coordinator.LogRecognized : null);

            if (opts.IsLive)
            {
                if (opts.WordTimestamps)
                    Console.WriteLine("  Note: --word-timestamps is ignored in live mode (file mode only).");

                var source = Transcriber.CreateAudioSource(opts.Mode, session.SampleRate);

                var label = opts.Mode switch
                {
                    CaptureMode.Mic => "Microphone",
                    CaptureMode.Loopback => "System audio (loopback)",
                    CaptureMode.Mix => "Microphone + System audio (mixed)",
                    _ => ""
                };

                if (translator is not null && coordinator is not null)
                {
                    try
                    {
                        Transcriber.RunLive(source, label, recognizer, coordinator.OnTextDelta);
                    }
                    finally
                    {
                        await coordinator.FlushAsync();
                    }
                }
                else
                {
                    Transcriber.RunLive(source, label, recognizer);
                }
            }
            else
            {
                // The decorators hide the timed interface: pass the recognizer itself for exact word times.
                var transcript = Transcriber.RunFile(opts.AudioFile!, recognizer, opts.WordTimestamps, out _,
                    session as ITimedUtteranceRecognizer);

                if (translator is not null && !string.IsNullOrWhiteSpace(transcript))
                    await StreamTranslationAsync(translator, transcript, opts.TargetLanguage!);
            }

            return 0;
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Audio capture failed.", StringComparison.Ordinal))
        {
            // Graceful handling for unavailable microphone / broken loopback devices.
            var detail = ex.InnerException?.Message ?? ex.Message;
            Console.WriteLine($"Error: {detail}");
            Console.WriteLine("Hint: check your audio devices — a microphone must be present for --mode mic,");
            Console.WriteLine("      and a working playback device for --mode loopback.");
            return 2;
        }
        catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException)
        {
            Console.WriteLine($"Error: {ex.Message}");
            Console.WriteLine(AppOptions.Usage);
            return 1;
        }
    }

    private static IStreamingSpeechRecognizer CreateNemotron(AppOptions opts)
    {
        var recognizer = RecognizerFactory.Create(new RecognizerFactoryOptions
        {
            ModelPath = opts.ModelPath,
            ExecutionProvider = opts.ExecutionProvider,
            Language = opts.LanguageArg,
            UseVad = opts.UseVad,
        });
        if (recognizer is NemotronUtteranceRecognizer nemotron)
        {
            Console.WriteLine($"  EP effective: {nemotron.ExecutionProvider.Summary}");
            if (nemotron.IsSingleLanguage)
                Console.WriteLine("  Model: single-language (no lang_id needed)");
            Console.WriteLine("  Use VAD: " + nemotron.VadStatus);
        }
        return recognizer;
    }

    private static IStreamingSpeechRecognizer CreateGigaAm(AppOptions opts)
    {
        var recognizer = RecognizerFactory.Create(new RecognizerFactoryOptions
        {
            ModelPath = opts.ModelPath,
            ExecutionProvider = opts.ExecutionProvider,
            Language = opts.LanguageArg,
            StreamingRightContextSeconds = opts.FutureMs is { } ms ? ms / 1000.0 : null,
        });
        Console.WriteLine($"  Model: GigaAM-Multilingual v2 (CPU, {recognizer.ChunkSamples * 1000 / recognizer.SampleRate} ms per step; "
            + (string.IsNullOrEmpty(opts.LanguageArg) ? "language detected by the model" : $"language {opts.LanguageArg}") + ")");
        if (opts.UseVad)
            Console.WriteLine("  Use VAD: not used (the stream runs continuously)");
        return recognizer;
    }

    private static ParakeetTdtRecognizer CreateParakeet(AppOptions opts)
    {
        var recognizer = new ParakeetTdtRecognizer(opts.ModelPath, executionProvider: opts.ExecutionProvider);
        if (!string.IsNullOrEmpty(opts.LanguageArg))
            recognizer.TrySetLanguage(opts.LanguageArg);
        Console.WriteLine($"  Model: Parakeet TDT (language {(recognizer.Language is null or "auto" ? "auto-detected" : recognizer.Language)}, blank-based endpointing)");
        Console.WriteLine(
            $"  Streaming: step {recognizer.ChunkSeconds:F2}s, commit after {recognizer.RightContextSeconds:F2}s, " +
            $"left context {recognizer.LeftContextSeconds:F2}s, preview={recognizer.PreviewEnabled}");
        if (opts.UseVad)
            Console.WriteLine("  Use VAD: not needed (Parakeet endpoints on blank frames)");
        return recognizer;
    }

    private static ITextTranslator? CreateTranslator(AppOptions opts)
    {
        if (!opts.TranslationEnabled)
            return null;

        if (string.Equals(opts.TranslateBackend, "native", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(opts.LiteRtModelPath))
                throw new ArgumentException("--litert-model-path is required when --translate-backend=native.");

            Console.WriteLine($"  Translate: {opts.TargetLanguage} via native LiteRT-LM ({opts.LiteRtBackend}, model={opts.LiteRtModelPath})");
            return new LiteRTLmNativeTranslator(new LiteRTLmNativeOptions
            {
                ModelPath = opts.LiteRtModelPath,
                Backend = opts.LiteRtBackend,
                NumThreads = opts.LiteRtNumThreads,
            });
        }

        Console.WriteLine($"  Translate: {opts.TargetLanguage} via {opts.TranslateUrl} (model={opts.TranslateModel})");
        return new LiteRTLmTranslator(new LiteRTLmOptions
        {
            BaseUrl = opts.TranslateUrl,
            Model = opts.TranslateModel,
        });
    }

    private static async Task StreamTranslationAsync(ITextTranslator translator, string text, string targetLang)
    {
        Console.WriteLine();
        Console.WriteLine(new string('-', 60));
        Console.WriteLine($"  Translation ({targetLang}):");

        try
        {
            await foreach (var token in translator.TranslateStreamAsync(text, targetLang))
                Console.Write(token);

            Console.WriteLine();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [translate] {ex.Message}");
        }

        Console.WriteLine(new string('-', 60));
    }
}

/// <summary>
/// Buffers live transcription deltas, splits off complete sentences, and streams
/// each sentence's translation to the console in parallel with ASR decoding.
/// </summary>
internal sealed class LiveTranslationCoordinator
{
    private readonly ITextTranslator _translator;
    private readonly string _targetLang;
    private readonly StringBuilder _buffer = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly List<Task> _inflight = new();
    private readonly SortedDictionary<long, string> _buffered = new();
    private long _nextSeq;
    private long _nextPrint = 1; // sequence numbers start at 1 (see Interlocked.Increment below)
    private int _consumed;

    public LiveTranslationCoordinator(ITextTranslator translator, string targetLang)
    {
        _translator = translator;
        _targetLang = targetLang;
    }

    public void OnTextDelta(string? delta)
    {
        if (string.IsNullOrEmpty(delta))
            return;

        _buffer.Append(delta);
        var sentences = SentenceSplitter.ExtractCompleteSentences(_buffer, ref _consumed);
        foreach (var sentence in sentences)
        {
            var seq = Interlocked.Increment(ref _nextSeq);
            var task = TranslateSentenceAsync(seq, sentence);
            lock (_inflight)
            {
                _inflight.RemoveAll(t => t.IsCompleted);
                _inflight.Add(task);
            }
        }
    }

    /// <summary>Serialized write of a recognized-text log line (shares the translation write lock).</summary>
    public void LogRecognized(string message)
    {
        _writeLock.Wait();
        try
        {
            Console.WriteLine($"[Recognizer] {message}");
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task FlushAsync()
    {
        var tail = _buffer.ToString(_consumed, _buffer.Length - _consumed).Trim();
        if (tail.Length > 0)
        {
            var seq = Interlocked.Increment(ref _nextSeq);
            var task = TranslateSentenceAsync(seq, tail);
            lock (_inflight)
            {
                _inflight.RemoveAll(t => t.IsCompleted);
                _inflight.Add(task);
            }
        }

        Task[] pending;
        lock (_inflight)
            pending = _inflight.ToArray();

        await Task.WhenAll(pending);
    }

    private async Task TranslateSentenceAsync(long seq, string sentence)
    {
        string text;
        try
        {
            var sb = new StringBuilder();
            await foreach (var token in _translator.TranslateStreamAsync(sentence, _targetLang))
                sb.Append(token);

            text = sb.ToString().Trim();
        }
        catch (Exception ex)
        {
            text = $"[translate error] {ex.Message}";
        }

        // Print strictly in sentence order: buffer completed translations and drain
        // contiguously, so a slow earlier sentence never lets a later one jump ahead.
        await _writeLock.WaitAsync();
        try
        {
            _buffered[seq] = text;
            DrainBuffered();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Prints every completed translation whose predecessors have already printed. Caller holds <see cref="_writeLock"/>.</summary>
    private void DrainBuffered()
    {
        while (_buffered.TryGetValue(_nextPrint, out var text))
        {
            _buffered.Remove(_nextPrint);
            _nextPrint++;
            Console.WriteLine();
            Console.WriteLine($"  [{_targetLang}] {text}");
            Console.WriteLine();
        }
    }
}

