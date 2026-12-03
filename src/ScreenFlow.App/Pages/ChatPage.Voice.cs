using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Media;
using ScreenFlow.Infrastructure.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.5.0) As mensagens de voz no chat, como no WhatsApp: o microfone ao lado da caixa de escrever grava (com a onda ao
/// vivo, pausar e parar), a gravação parada vira uma prévia para ouvir antes de mandar, e cada mensagem tem o seu player.
/// </summary>
public partial class ChatPage
{
    /// <summary>Quadros de 20 ms por barra da onda ao vivo (100 ms: a onda anda devagar, dá para ver a fala).</summary>
    private const int LiveFramesPerBar = 5;
    /// <summary>Sem nenhum quadro novo do microfone por este tempo (sem estar pausado), a gravação para: ele sumiu.</summary>
    private const int StallMs = 3000;
    private static readonly TimeSpan SkipStep = TimeSpan.FromSeconds(5);

    private DispatcherTimer? _voiceTimer;
    /// <summary>A gravação parada, esperando para ir (a prévia).</summary>
    private RecordedVoiceNote? _voiceDraft;
    /// <summary>De quem é a gravação que está abrindo o microfone (o servidor ou a conversa privada).</summary>
    private object? _voiceOwner;
    private bool _voiceStarting;
    private int _voiceFrames;
    private long _voiceChangedAt;

    private static VoiceNoteService Voices => AppServices.VoiceNotes;

    private void InitializeVoice()
    {
        Voices.Problem += message => _shell.Toast(message, ToastKind.Warning);
        PreviewKeyDown += OnVoicePreviewKeyDown;
    }

    // ───────────────────────── Gravar ─────────────────────────

    private async void Mic_Click(object sender, RoutedEventArgs e)
    {
        if (_voiceStarting || Voices.IsRecording || _voiceDraft is not null) return;
        if (AppServices.DemoMode)
        {
            _shell.Toast("No modo de exemplo o microfone não abre.", ToastKind.Info);
            return;
        }
        _voiceStarting = true;
        _voiceOwner = ComposerOwner;
        ShowVoiceBar(recording: true);
        VoiceClock.Text = "…";
        VoiceLiveWave.Levels = null;
        var (problem, blocked) = await Voices.StartRecordingAsync();
        _voiceStarting = false;
        if (problem is not null)
        {
            HideVoiceBar();
            if (blocked) _shell.Toast(problem, ToastKind.Warning, "Abrir as configurações", OpenMicrophonePrivacy);
            else _shell.Toast(problem, ToastKind.Warning);
            return;
        }
        if (Voices.Recorder is not { } recorder) return;
        if (!Equals(ComposerOwner, _voiceOwner))
        {
            // Trocou de conversa enquanto o microfone abria: nada foi gravado ainda.
            Voices.DiscardRecording();
            HideVoiceBar();
            return;
        }
        recorder.LimitReached += () => Dispatcher.BeginInvoke(() =>
        {
            if (Voices.Recorder == recorder) StopVoiceToPreview("Chegou no limite de 5 minutos: ouça e mande quando quiser.");
        });
        _voiceFrames = 0;
        _voiceChangedAt = Environment.TickCount64;
        _voiceTimer ??= CreateVoiceTimer();
        _voiceTimer.Start();
        VoicePauseButton.Content = "";
        VoicePauseButton.ToolTip = "Pausar a gravação";
        UpdateVoiceHint();
        OnVoiceTick();
    }

    private DispatcherTimer CreateVoiceTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) => OnVoiceTick();
        return timer;
    }

    /// <summary>O relógio, a bolinha piscando e a onda ao vivo; e para sozinho se o microfone sumir.</summary>
    private void OnVoiceTick()
    {
        if (Voices.Recorder is not { } recorder)
        {
            _voiceTimer?.Stop();
            return;
        }
        var capacity = Math.Max(1, VoiceLiveWave.Capacity);
        var recent = recorder.RecentLevels(capacity * LiveFramesPerBar + LiveFramesPerBar, out var frames);
        var now = Environment.TickCount64;
        var paused = recorder.Paused;
        // (1.6.0) "Fulano está gravando áudio…" (o aviso só sai de poucos em poucos segundos).
        if (!paused) NotifyRecording(true);
        if (frames != _voiceFrames || paused)
        {
            _voiceFrames = frames;
            _voiceChangedAt = now;
        }
        else if (now - _voiceChangedAt > StallMs)
        {
            StopVoiceToPreview(frames == 0
                ? "O microfone não mandou som nenhum. Confira o microfone em Configurações › Voz e sala."
                : "O microfone parou de mandar som (foi desconectado?). A gravação parou aqui.");
            return;
        }
        var duration = frames * VoiceNote.FrameMs;
        var left = (VoiceNote.MaxDurationMs - duration) / 1000;
        VoiceClock.Text = left <= 30 ? $"{VoiceNote.Clock(duration)} · faltam {Math.Max(0, left)} s" : VoiceNote.Clock(duration);
        VoiceClock.SetResourceReference(TextBlock.ForegroundProperty, left <= 30 ? "Amber" : "Text");
        VoiceRecordingDot.Opacity = paused ? 0.35 : now / 500 % 2 == 0 ? 1 : 0.3;
        VoiceLiveWave.Levels = VoiceNoteBuilder.LiveBars(recent, frames, LiveFramesPerBar, capacity);
    }

    private void VoicePause_Click(object sender, RoutedEventArgs e)
    {
        if (Voices.Recorder is not { } recorder) return;
        recorder.Paused = !recorder.Paused;
        VoicePauseButton.Content = recorder.Paused ? "" : "";
        VoicePauseButton.ToolTip = recorder.Paused ? "Continuar gravando" : "Pausar a gravação";
        UpdateVoiceHint();
        OnVoiceTick();
    }

    private void VoiceStop_Click(object sender, RoutedEventArgs e) => StopVoiceToPreview();

    /// <summary>Para de gravar e mostra a prévia (para ouvir antes de mandar). Curta demais: some com um aviso.</summary>
    private void StopVoiceToPreview(string? message = null)
    {
        _voiceTimer?.Stop();
        var note = Voices.FinishRecording();
        if (note is null)
        {
            HideVoiceBar();
            _shell.Toast(message ?? "A gravação ficou curta demais para mandar (grave pelo menos meio segundo).", ToastKind.Info);
            return;
        }
        _voiceDraft = note;
        ShowVoiceBar(recording: false);
        if (message is not null) _shell.Toast(message, ToastKind.Info);
    }

    private void VoiceSend_Click(object sender, RoutedEventArgs e) => SendVoice();

    /// <summary>Manda a gravação (gravando ainda: para e manda) na conversa aberta.</summary>
    private void SendVoice()
    {
        if (_voiceStarting) return;
        if (Voices.IsRecording)
        {
            _voiceTimer?.Stop();
            _voiceDraft = Voices.FinishRecording();
            if (_voiceDraft is null)
            {
                HideVoiceBar();
                _shell.Toast("A gravação ficou curta demais para mandar (grave pelo menos meio segundo).", ToastKind.Info);
                return;
            }
        }
        if (_voiceDraft is not { } note) return;
        string? problem;
        try
        {
            problem = DirectMode
                ? AppServices.Direct.SendVoice(note)
                : AppServices.Room.SendVoice(note, _reply) ? null : AppServices.Room.Error ?? "A mensagem de voz não foi enviada.";
        }
        catch (Exception exception)
        {
            Log.Warn($"Mensagem de voz não foi enviada: {exception.Message}");
            problem = "A mensagem de voz não foi enviada.";
        }
        if (problem is not null)
        {
            // Fica a prévia, para tentar de novo.
            ShowVoiceBar(recording: false);
            _shell.Toast(problem, ToastKind.Warning);
            return;
        }
        Voices.ClosePreview();
        _voiceDraft = null;
        ClearReply();
        HideVoiceBar();
        _stickToBottom = true;
    }

    private void VoiceDiscard_Click(object sender, RoutedEventArgs e) => DiscardVoice();

    private void DiscardVoice()
    {
        _voiceTimer?.Stop();
        Voices.DiscardRecording();
        Voices.ClosePreview();
        _voiceDraft = null;
        HideVoiceBar();
    }

    /// <summary>Esc descarta e Enter manda, com a barra da gravação na tela (e o foco fora de uma caixa de texto).</summary>
    private void OnVoicePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (VoiceBar.Visibility != Visibility.Visible || Keyboard.FocusedElement is TextBox) return;
        if (e.Key == Key.Escape)
        {
            DiscardVoice();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && Keyboard.FocusedElement is not Button { Name: not "VoiceSendButton" })
        {
            SendVoice();
            e.Handled = true;
        }
    }

    private void ShowVoiceBar(bool recording)
    {
        VoiceBar.Visibility = Visibility.Visible;
        ComposerRow.Visibility = Visibility.Collapsed;
        if (!recording) NotifyRecording(false);
        VoiceRecordingButtons.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        VoiceLivePanel.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        VoicePreview.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        VoicePreview.Content = !recording && _voiceDraft is { } note ? Voices.PreviewFor(note) : null;
        VoiceSendButton.ToolTip = recording ? "Parar e mandar (Enter)" : "Mandar a mensagem de voz (Enter)";
        UpdateVoiceHint();
        if (IsVisible) VoiceSendButton.Focus();
    }

    private void HideVoiceBar()
    {
        NotifyRecording(false);
        VoiceBar.Visibility = Visibility.Collapsed;
        ComposerRow.Visibility = Visibility.Visible;
        VoicePreview.Content = null;
        VoiceLiveWave.Levels = null;
        UpdateComposerHint();
        if (IsVisible && !AppServices.DemoMode) Composer.Focus();
    }

    /// <summary>O que fazer, embaixo da barra; e o aviso quando a voz do canal está ouvindo junto.</summary>
    private void UpdateVoiceHint()
    {
        var room = AppServices.Room;
        var recording = Voices.IsRecording || _voiceStarting;
        var paused = Voices.Recorder?.Paused == true;
        var openMic = recording && !paused && room.InVoice && !room.Muted;
        ComposerHint.Text = (recording, paused, openMic) switch
        {
            (false, _, _) => "Ouça antes de mandar · Enter manda · Esc descarta",
            (_, true, _) => "Gravação pausada · continue quando quiser · Enter manda · Esc descarta",
            (_, _, true) => "Você está num canal de voz com o microfone aberto: quem está nele também ouve enquanto você grava",
            _ => "Gravando do microfone das Configurações (até 5 minutos) · Enter manda · Esc descarta",
        };
        ComposerHint.SetResourceReference(TextBlock.ForegroundProperty, openMic ? "Amber" : "TextSubtle");
    }

    /// <summary>Para o rascunho de quem era a conversa: gravando, para (vira prévia). Esconde a barra.</summary>
    private RecordedVoiceNote? TakeVoiceDraft()
    {
        if (_voiceStarting) return null; // o microfone ainda abrindo: quando abrir, vê que trocou e descarta
        if (Voices.IsRecording)
        {
            _voiceTimer?.Stop();
            _voiceDraft = Voices.FinishRecording();
        }
        var draft = _voiceDraft;
        if (VoiceBar.Visibility == Visibility.Visible || draft is not null)
        {
            Voices.ClosePreview();
            _voiceDraft = null;
            VoiceBar.Visibility = Visibility.Collapsed;
            ComposerRow.Visibility = Visibility.Visible;
            VoicePreview.Content = null;
        }
        return draft;
    }

    private void RestoreVoiceDraft(RecordedVoiceNote? note)
    {
        if (note is null) return;
        _voiceDraft = note;
        ShowVoiceBar(recording: false);
    }

    private static void OpenMicrophonePrivacy()
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true }); }
        catch (Exception exception) { Log.Debug($"Configurações de privacidade do microfone: {exception.Message}"); }
    }

    // ───────────────────────── O player de cada mensagem ─────────────────────────

    private static VoiceNoteItem? VoiceItemOf(object sender) => (sender as FrameworkElement)?.DataContext as VoiceNoteItem;

    private void VoicePlay_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceItemOf(sender) is { } item) Voices.Toggle(item);
    }

    /// <summary>As setas no botão do player andam 5 segundos para trás ou para frente.</summary>
    private void VoicePlay_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (VoiceItemOf(sender) is not { } item) return;
        if (e.Key == Key.Left) Voices.Skip(item, -SkipStep);
        else if (e.Key == Key.Right) Voices.Skip(item, SkipStep);
        else return;
        e.Handled = true;
    }

    private void VoiceSpeed_Click(object sender, RoutedEventArgs e) => Voices.CycleSpeed();

    private void VoiceWave_SeekRequested(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VoiceItemOf(sender) is { } item) Voices.Seek(item, e.NewValue);
        e.Handled = true;
    }

    private void VoiceRestart_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceItemOf(sender) is not { } item) return;
        Voices.Seek(item, 0);
        if (!item.IsPlaying) Voices.Toggle(item);
    }

    private void VoiceBack_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceItemOf(sender) is { } item) Voices.Skip(item, -SkipStep);
    }

    private void VoiceForward_Click(object sender, RoutedEventArgs e)
    {
        if (VoiceItemOf(sender) is { } item) Voices.Skip(item, SkipStep);
    }

    // ───────────────────────── Capturas de tela ─────────────────────────

    /// <summary>
    /// Capturas do CI: a barra gravando (a onda e o relógio de exemplo; o microfone não abre) ou, com
    /// <paramref name="levels"/> null, a barra fechada de novo.
    /// </summary>
    internal void ShowRecordingDemo(IReadOnlyList<byte>? levels, int durationMs)
    {
        if (levels is null)
        {
            VoiceRecordingDot.Opacity = 1;
            HideVoiceBar();
            return;
        }
        ShowVoiceBar(recording: true);
        VoiceClock.Text = VoiceNote.Clock(durationMs);
        VoiceClock.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        VoiceRecordingDot.Opacity = 1;
        VoiceLiveWave.Levels = levels;
        ComposerHint.Text = "Gravando do microfone das Configurações (até 5 minutos) · Enter manda · Esc descarta";
        ComposerHint.SetResourceReference(TextBlock.ForegroundProperty, "TextSubtle");
    }
}
