using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.7.1) Embaixo dos canais, como na prévia: a "Voz conectada" (canal · servidor, sair e os botões de tela, câmera, festa
/// de música e controle remoto) e o seu cartão (foto com o status, nome, microfone, fone, mixer e configurações).
/// Substitui o menu antigo da esquerda, que saiu da janela.
/// </summary>
public partial class ChatPage
{
    /// <summary>O seu cartão (as capturas de tela abrem o menu do status nele).</summary>
    internal FrameworkElement UserCardAnchor => DockProfile;

    /// <summary>Onde abrir o cartão de perfil de alguém da lista de membros (as capturas usam).</summary>
    internal FrameworkElement MembersAnchor => PeopleCard.IsVisible ? MembersList : DockProfile;

    private void UpdateUserDock()
    {
        var room = AppServices.Room;
        var presence = AppServices.Presence;
        var name = AppServices.Settings.Current.DeviceName;
        DockAvatar.Colors = AvatarColors.For(room.SelfId);
        DockAvatar.Initial = AvatarColors.Initial(name);
        DockAvatar.Photo = room.SelfPhoto;
        DockAvatar.Status = presence.Effective;
        DockName.Text = name;
        DockStatus.Text = presence.CustomStatus is { Length: > 0 } custom ? custom : UserStatuses.Label(presence.Effective);

        var inVoice = room.InVoice || room.IsJoining;
        VoiceDock.Visibility = inVoice ? Visibility.Visible : Visibility.Collapsed;
        if (inVoice)
        {
            var channel = room.VoiceChannel ?? room.SuggestedVoiceChannel;
            var server = room.VoiceServer ?? room.Active;
            DockVoiceTitle.Text = room.IsJoining && !room.InVoice ? "Conectando…" : "Voz conectada";
            // O nome do canal da voz já traz o servidor ("Geral · teste"): só o da sala da rede ganha o nome dela.
            DockVoiceText.Text = room.VoiceChannel is null || room.VoiceServer is { IsSpace: false } ? $"{channel} · {server.DisplayName}" : channel;
            UpdateSignal(room.VoiceServer);
            DockVoiceText.ToolTip = DockVoiceText.Text;
            var transmit = _shell.TransmitPage;
            var live = transmit.IsRunning;
            var mode = transmit.LiveMode;
            SetDockState(DockScreenButton, live && mode == StreamMode.Screen);
            DockScreenButton.ToolTip = live && mode == StreamMode.Screen ? "Parar de transmitir a tela" : "Transmitir a tela";
            SetDockState(DockCameraButton, live && (mode == StreamMode.Camera || transmit.LiveCamera));
            DockCameraButton.ToolTip = live && mode == StreamMode.Screen ? (transmit.LiveCamera ? "Tirar a câmera de junto da tela" : "Mandar a câmera junto da tela")
                : live && mode == StreamMode.Camera ? "Desligar a câmera" : "Ligar a câmera";
            SetDockState(DockPartyButton, live && mode == StreamMode.AudioOnly);
            DockPartyButton.ToolTip = live && mode == StreamMode.AudioOnly ? "Parar a festa de música" : "Começar uma festa de música";
            var canControl = _shell.CallIfCreated?.CanRemoteControl == true;
            DockRemoteButton.IsEnabled = canControl;
            DockRemoteButton.ToolTip = canControl ? "Pedir, usar ou largar o controle remoto" : "Controle remoto: assista a uma tela de alguém que libere o controle";
        }

        // Microfone e fone: vermelhos quando desligados (fora da voz também, como no Discord: valem para a próxima vez).
        var micOff = room.MicrophoneOff;
        DockMicButton.Content = micOff ? "" : "";
        DockMicButton.SetResourceReference(ForegroundProperty, micOff ? "Danger" : "TextMuted");
        DockMicButton.ToolTip = micOff ? "Ligar o microfone" : "Desligar o microfone";
        DockDeafenButton.SetResourceReference(ForegroundProperty, room.Deafened ? "Danger" : "TextMuted");
        DockDeafenButton.ToolTip = room.Deafened ? "Ligar o som" : "Desligar o som de todo mundo";
    }

    /// <summary>
    /// (1.7.2) O ping até quem está na sua voz (a média) nas barras: até 80 ms, três barras verdes; até 160 ms, duas
    /// amarelas; acima, uma vermelha. Sozinho na voz (ou só com versões antigas, que não respondem), as barras ficam cinza.
    /// </summary>
    private void UpdateSignal(RoomServer? server)
    {
        var ping = server?.VoicePing;
        var (bars, brush, label) = SignalLevel.Of(ping);
        DockPing.Text = ping is { } ms ? $"{Math.Round(ms):0} ms" : "—";
        DockPing.SetResourceReference(TextBlock.ForegroundProperty, brush);
        Rectangle[] all = [DockBar1, DockBar2, DockBar3];
        for (var i = 0; i < all.Length; i++)
        {
            all[i].SetResourceReference(Shape.FillProperty, i < bars ? brush : "Border");
            all[i].Opacity = i < bars ? 1 : 0.9;
        }
        DockSignal.ToolTip = ping is { } value
            ? $"Ping da voz: {Math.Round(value):0} ms ({label}). É o tempo de ida e volta até quem está no canal com você (a média)."
            : "Ping da voz: ninguém respondeu ainda (sozinho no canal, ou os outros estão numa versão antiga).";
    }

    private static void SetDockState(Button button, bool on)
    {
        button.SetResourceReference(BackgroundProperty, on ? "AccentSoft" : "Surface");
        button.SetResourceReference(ForegroundProperty, on ? "AccentText" : "TextMuted");
    }

    private void DockVoice_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _shell.OpenCall();

    private async void DockLeave_Click(object sender, RoutedEventArgs e) => await AppServices.Room.LeaveVoiceAsync();

    private void DockScreen_Click(object sender, RoutedEventArgs e) => _shell.Call.DockScreen();

    private void DockCamera_Click(object sender, RoutedEventArgs e) => _shell.Call.DockCamera();

    private void DockParty_Click(object sender, RoutedEventArgs e) => _shell.Call.DockParty();

    private void DockRemote_Click(object sender, RoutedEventArgs e)
    {
        _shell.OpenCall();
        _shell.Call.DockRemote();
    }

    private void DockMic_Click(object sender, RoutedEventArgs e)
    {
        var room = AppServices.Room;
        if (room.Deafened) room.SetDeafened(false);
        else room.ToggleMute();
        UpdateUserDock();
    }

    private void DockDeafen_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Room.ToggleDeafen();
        UpdateUserDock();
    }

    private void DockMixer_Click(object sender, RoutedEventArgs e) => _shell.ToggleMixer(DockMixerButton);

    private void DockSettings_Click(object sender, RoutedEventArgs e) => _shell.OpenSettings(SettingsTab.General);

    private void DockProfile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _shell.ShowStatusMenu(DockProfile);
}

