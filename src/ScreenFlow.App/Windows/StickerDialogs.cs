using System.Windows;
using System.Windows.Controls;

namespace ScreenFlow.App.Windows;

/// <summary>(1.5.0) Pede um nome: um pacote de figurinhas novo, o nome novo de um pacote ou de uma figurinha.</summary>
public static class NameDialog
{
    /// <summary>O nome digitado (sem espaços nas pontas), ou null quando a pessoa cancelou.</summary>
    public static string? Ask(Window? owner, string title, string message, string? initial, string placeholder, int maxLength, string confirmText)
    {
        var window = Build(owner, title, message, initial, placeholder, maxLength, confirmText, out var box);
        return window.ShowDialog() == true ? box.Text.Trim() : null;
    }

    /// <summary>Monta a janela sem abrir (as capturas de tela do CI usam direto).</summary>
    internal static Window Build(Window? owner, string title, string message, string? initial, string placeholder, int maxLength, string confirmText, out TextBox nameBox)
    {
        var box = nameBox = new TextBox { MaxLength = maxLength, Tag = placeholder, Text = initial ?? string.Empty };
        var window = Dialog.Create(Dialog.Usable(owner), "", "IconTileViolet", title, message, box, confirmText, "Cancelar", null, out var ok);
        void Update() => ok.IsEnabled = box.Text.Trim().Length > 0 && box.Text.Trim() != (initial ?? string.Empty).Trim();
        box.TextChanged += (_, _) => Update();
        Update();
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        return window;
    }
}
