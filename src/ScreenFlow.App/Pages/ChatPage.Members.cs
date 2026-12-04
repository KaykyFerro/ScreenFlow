using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ScreenFlow.App.Services;
using ScreenFlow.App.Windows;
using ScreenFlow.Core.Media;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Pages;

/// <summary>
/// (1.7.1) A coluna de membros como na prévia: o cartão de Atividade em cima (quem está ao vivo ou na festa de música) e
/// as pessoas agrupadas pelo cargo mais alto (DONO, cada cargo, MEMBRO e OFFLINE), com a cor do cargo no nome.
/// </summary>
public partial class ChatPage
{
    /// <summary>Quanto mostrar de quem está offline (quem já passou pelo servidor), para a lista não crescer sem fim.</summary>
    private const int MaxOfflineShown = 40;

    private string? _membersSignature;
    private RoomPersonRow? _activityPerson;

    private void UpdateMembers(string selfStatus)
    {
        var room = AppServices.Room;
        var server = room.Active;
        var rules = server.Rules;
        var space = server.IsSpace;
        var entries = new List<object>();

        var self = new MemberItem(room.SelfId, room.SelfName, AvatarColors.For(room.SelfId), room.SelfPhoto, AppServices.Presence.Effective,
            selfStatus, _shell.IsTransmitting, null, false, false, true, null, null);
        var online = new List<MemberItem> { self };
        foreach (var person in room.People)
            online.Add(new MemberItem(person.Id, person.Name, person.Avatar, person.Photo, person.Presence, person.StatusText,
                person.IsLive, null, false, false, false, person, null));

        if (!space)
        {
            entries.Add(new MemberHeader($"ONLINE — {online.Count}"));
            entries.AddRange(online.OrderBy(m => m.IsSelf ? 0 : 1).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase));
        }
        else
        {
            // O grupo de cada pessoa é o cargo mais alto dela (o dono acima de todos, quem não tem cargo em MEMBRO).
            var groups = new List<(int Rank, string Title, List<MemberItem> People)>();
            List<MemberItem> GroupFor(int rank, string title)
            {
                foreach (var group in groups)
                    if (group.Rank == rank && group.Title == title) return group.People;
                var created = new List<MemberItem>();
                groups.Add((rank, title, created));
                return created;
            }
            foreach (var member in online)
            {
                if (rules.IsOwner(member.Id))
                {
                    GroupFor(int.MaxValue, "Dono").Add(member with { NameBrush = Brush("Amber"), Crown = true, Role = "Dono" });
                    continue;
                }
                var roles = rules.RolesOf(member.Id);
                if (roles.Count == 0)
                {
                    GroupFor(0, "Membro").Add(member);
                    continue;
                }
                var top = roles[0];
                Brush? color = rules.ColorOf(member.Id) is { } rgb ? Frozen(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)) : Brush("Cyan");
                GroupFor(top.Position, top.Name).Add(member with { NameBrush = color, Role = string.Join(", ", roles.Select(r => r.Name)) });
            }
            foreach (var (_, title, people) in groups.OrderByDescending(g => g.Rank))
            {
                entries.Add(new MemberHeader($"{title.ToUpperInvariant()} — {people.Count}"));
                entries.AddRange(people.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase));
            }

            // Quem já passou pelo servidor e não está online agora.
            var here = online.Select(m => m.Id).ToHashSet();
            var offline = (server.KnownMembers?.All ?? [])
                .Where(m => !here.Contains(m.Id) && !rules.IsExcluded(m.Id, DateTimeOffset.UtcNow))
                .OrderByDescending(m => m.LastSeen).Take(MaxOfflineShown)
                .OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(m => new MemberItem(m.Id, m.Name, AvatarColors.For(m.Id), null, null, string.Empty, false,
                    rules.IsOwner(m.Id) ? Brush("Amber") : null, rules.IsOwner(m.Id), true, false, null, null))
                .ToList();
            if (offline.Count > 0)
            {
                entries.Add(new MemberHeader($"OFFLINE — {offline.Count}"));
                entries.AddRange(offline);
            }
        }

        // Só troca a lista quando algo que aparece nela mudou (o room.Changed chega várias vezes por segundo).
        var signature = string.Join("|", entries.Select(e => e switch
        {
            MemberHeader h => h.Text,
            MemberItem m => $"{m.Id}:{m.Name}:{m.Subtitle}:{m.Status}:{m.SubtitleAccent}:{m.Photo?.GetHashCode()}:{(m.NameBrush as SolidColorBrush)?.Color}:{m.Crown}",
            _ => string.Empty,
        }));
        if (signature != _membersSignature)
        {
            _membersSignature = signature;
            MembersList.ItemsSource = entries;
            // Um cargo pode ter mudado: o cargo e a cor ao lado dos nomes nas mensagens também.
            if (_messages is not null) ApplyRoles(_messages);
        }
        UpdateActivity();
    }

    private Brush? Brush(string key) => TryFindResource(key) as Brush;

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>O cartão de Atividade: quem está na festa de música (com a onda) ou transmitindo (com o Assistir).</summary>
    private void UpdateActivity()
    {
        var people = AppServices.Room.People;
        var person = people.FirstOrDefault(p => p.IsLive && p.LiveMode == StreamMode.AudioOnly) ?? people.FirstOrDefault(p => p.IsLive);
        _activityPerson = person;
        ActivityPanel.Visibility = person is null ? Visibility.Collapsed : Visibility.Visible;
        if (person is null) return;
        ActivityAvatar.Colors = person.Avatar;
        ActivityAvatar.Initial = person.Initial;
        ActivityAvatar.Photo = person.Photo;
        ActivityAvatar.Status = person.Presence;
        ActivityName.Text = person.Name;
        var party = person.LiveMode == StreamMode.AudioOnly;
        var audience = person.Viewers switch
        {
            0 => string.Empty,
            1 => party ? " · 1 ouvindo" : " · 1 assistindo",
            var n => party ? $" · {n} ouvindo" : $" · {n} assistindo",
        };
        ActivityText.Text = (party ? "Festa de música" : $"Transmitindo {person.LiveDescription}") + audience;
        ActivityWave.Visibility = party ? Visibility.Visible : Visibility.Collapsed;
        ActivityWatch.Visibility = party ? Visibility.Collapsed : Visibility.Visible;
        ActivityWatch.Content = person.ActionText;
        if (party && ActivityWave.Children.Count == 0)
            for (var i = 0; i < 22; i++)
            {
                var bar = new Rectangle { Width = 3, RadiusX = 1.5, RadiusY = 1.5, Margin = new Thickness(0, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
                    Height = 6 + Math.Abs(Math.Sin(i * 1.7 + 4.5)) * 22, Opacity = 0.85 };
                bar.SetResourceReference(Shape.FillProperty, "Accent");
                ActivityWave.Children.Add(bar);
            }
    }

    private void ActivityCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_activityPerson is { } person) _shell.WatchPerson(person);
    }

    private void ActivityWatch_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_activityPerson is { } person) _shell.WatchPerson(person);
    }

    /// <summary>Clicar numa pessoa abre o cartão de perfil dela (com mensagem direta e assistir).</summary>
    private void MemberRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not MemberItem member) return;
        e.Handled = true;
        if (member.IsSelf)
        {
            ProfileCard.Show(element, ProfileCardData.Self());
            return;
        }
        if (member.Person is not { } person) return;
        ProfileCard.Show(element, ProfileCardData.From(person, () => OpenDirect(person.Id, person.Name), () => _shell.WatchPerson(person), member.Role));
    }

    private void MemberRow_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MemberItem { Person: { } person } } element) return;
        e.Handled = true;
        OpenPersonMenu(element, person);
    }

    private void MemberMessage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MemberItem { Person: { } person }) OpenDirect(person.Id, person.Name);
    }

    /// <summary>(1.7.1) Clicar no título de uma categoria (▾ CANAIS DE TEXTO) recolhe ou abre os canais dela, como no Discord.</summary>
    private void Category_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DockPanel { Tag: FrameworkElement list } header) return;
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null) return;
        var open = list.Visibility != Visibility.Visible;
        list.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (header.Children.OfType<TextBlock>().FirstOrDefault() is { } title)
            title.Text = (open ? "▾ " : "▸ ") + title.Text[2..];
    }

    /// <summary>
    /// (1.7.1) O cargo ao lado do nome nas mensagens (DONO, ADMIN...) e a cor do cargo no nome, como na prévia. Numa
    /// conversa privada vale o cargo no servidor aberto (o mesmo que a lista de membros mostra).
    /// </summary>
    private void ApplyRoles(IEnumerable<ChatRow> rows)
    {
        var server = AppServices.Room.Active;
        var rules = server.Rules;
        foreach (var row in rows)
        {
            if (!server.IsSpace)
            {
                row.RoleTag = null;
                row.NameBrush = null;
                continue;
            }
            if (rules.IsOwner(row.AuthorId))
            {
                row.RoleTag = "DONO";
                row.NameBrush = Brush("Amber");
                continue;
            }
            var roles = rules.RolesOf(row.AuthorId);
            row.RoleTag = roles.Count > 0 ? roles[0].Name.ToUpperInvariant() : null;
            row.NameBrush = rules.ColorOf(row.AuthorId) is { } rgb ? Frozen(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb))
                : roles.Count > 0 ? Brush("Cyan") : null;
        }
    }
}
