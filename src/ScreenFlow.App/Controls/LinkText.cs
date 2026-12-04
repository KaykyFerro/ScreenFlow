using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using ScreenFlow.App.Services;
using ScreenFlow.Core.Diagnostics;
using ScreenFlow.Core.Room;

namespace ScreenFlow.App.Controls;

/// <summary>
/// (1.6.0) Texto de mensagem com links: <c>LinkText.Parts</c> enche o <see cref="TextBlock"/> com o texto e os links
/// clicáveis. Clicar abre o endereço no navegador padrão do Windows, sem pergunta; só http e https (o resto nunca vira link).
/// </summary>
public static class LinkText
{
    public static readonly DependencyProperty PartsProperty = DependencyProperty.RegisterAttached(
        "Parts", typeof(IReadOnlyList<ChatTextPart>), typeof(LinkText), new PropertyMetadata(null, OnPartsChanged));

    public static IReadOnlyList<ChatTextPart>? GetParts(DependencyObject element) => (IReadOnlyList<ChatTextPart>?)element.GetValue(PartsProperty);

    public static void SetParts(DependencyObject element, IReadOnlyList<ChatTextPart>? value) => element.SetValue(PartsProperty, value);

    private static void OnPartsChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBlock block) return;
        block.Inlines.Clear();
        if (e.NewValue is not IReadOnlyList<ChatTextPart> parts) return;
        foreach (var part in parts)
        {
            // (1.7.0) Emoji do servidor: a imagem no lugar do ":nome:" (enquanto o arquivo não chega, o texto fica).
            if (part.Emoji is { } emoji && AppServices.Room.EmojiImageFor(emoji.Icon.Id) is { } picture)
            {
                var image = new System.Windows.Controls.Image { Source = picture, Width = 24, Height = 24, ToolTip = emoji.Code, Stretch = System.Windows.Media.Stretch.Uniform };
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(image, System.Windows.Media.BitmapScalingMode.HighQuality);
                block.Inlines.Add(new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Center });
                continue;
            }
            if (part.Url is not { } url)
            {
                block.Inlines.Add(new Run(part.Text));
                continue;
            }
            var realDomain = new IdnMapping().GetUnicode(url.IdnHost);
            var link = new Hyperlink(new Run(part.Text)) { ToolTip = $"Domínio real: {realDomain}\nHost canônico: {url.IdnHost}\n{url.AbsoluteUri}", Cursor = Cursors.Hand, TextDecorations = null };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentText");
            link.Click += (_, _) => Open(url);
            block.Inlines.Add(link);
        }
    }

    /// <summary>Abre o endereço no navegador padrão do Windows. Só http e https; devolve false se não abriu.</summary>
    public static bool Open(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) return false;
        try
        {
            // O Windows abre no navegador padrão (a própria pessoa escolheu qual é).
            Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.Warn($"O link não abriu: {exception.Message}");
            return false;
        }
    }
}
