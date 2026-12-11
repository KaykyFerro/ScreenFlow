using System.Text.RegularExpressions;
using ScreenFlow.Core;
using ScreenFlow.Core.PrivateNetwork;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests.PrivateNetwork;

/// <summary>
/// O que o instalador faz (e deliberadamente não faz) pela rede privada. O script é lido como texto: o Inno Setup não roda no CI de testes,
/// mas o que ele registra no Windows (protocolo screenflow://, tarefa opcional, remoção elevada do serviço) precisa bater com o app.
/// </summary>
public sealed class InstallerTests
{
    private static readonly string Installer = File.ReadAllText(Path.Combine(FindRoot(), "installer", "ScreenFlow.iss"));

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ScreenFlow.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Não achei a raiz do repositório.");
    }

    private static string Line(string pattern)
    {
        var match = Regex.Match(Installer, pattern, RegexOptions.Multiline);
        Assert.True(match.Success, $"Não achei \"{pattern}\" no instalador.");
        return match.Groups[0].Value;
    }

    [Fact]
    public void TheProtocolIsRegisteredForTheInstallingUserOnlyWithTheExactCommand()
    {
        var command = Line(@"^Root: HKCU; Subkey: ""Software\\Classes\\screenflow\\shell\\open\\command"".*$");
        // O Windows entrega o link como UM argumento, entre aspas: o app (DeepLink.Parse) recusa qualquer coisa a mais.
        Assert.Contains("\"\"{app}\\{#MyAppExeName}\"\" \"\"%1\"\"\"", command);
        Assert.Contains("uninsdeletekey", command);
        var root = Line(@"^Root: HKCU; Subkey: ""Software\\Classes\\screenflow"";.*URL Protocol.*$");
        Assert.Contains("uninsdeletekey", root);
        // Nada em HKLM: o instalador é por usuário e não pode mexer na máquina inteira.
        Assert.DoesNotMatch(@"^Root: HKLM.*screenflow", Installer);
    }

    [Fact]
    public void TheLinkTheProtocolOpensIsTheOneTheAppAccepts()
    {
        Assert.Equal("screenflow://network/join/", Invite.LinkPrefix);
        Assert.Equal("screenflow", Invite.LinkPrefix[..Invite.LinkPrefix.IndexOf(':')]);
    }

    [Fact]
    public void ThePrivateNetworkTaskIsOptInAndNeverInstallsTheServiceItself()
    {
        var task = Line(@"^Name: ""redeprivada"".*$");
        Assert.Contains("unchecked", task);
        // O serviço roda como SYSTEM: quem pede a permissão de administrador é um clique dentro do app, nunca o instalador sem aviso.
        Assert.DoesNotContain("--instalar-rede", Installer);
        Assert.Contains(StartupOptions.PrivateNetworkArgument, Installer);
        Assert.Equal("--rede-privada", StartupOptions.PrivateNetworkArgument);
    }

    [Fact]
    public void TheUninstallerAsksForPermissionToRemoveTheServiceAndSaysHowWhenItCannot()
    {
        var run = Line(@"^\s*if ShellExec\('runas'.*$");
        Assert.Contains("--remover-rede", run);
        Assert.Contains("ScreenFlowNetwork", Installer);
        Assert.Contains("sc delete ScreenFlowNetwork", Installer);
        // Desinstalação silenciosa não abre UAC por conta própria.
        Assert.Contains("UninstallSilent", Installer);
    }

    [Fact]
    public void StartupOptionsAcceptThePrivateNetworkRequestFromTheInstallerFile()
    {
        var fromFile = StartupOptions.ParseFile("--modo-servidor --rede-privada");
        Assert.True(fromFile.PrivateNetwork);
        Assert.True(fromFile.Any);
        Assert.Equal(ServerRole.Host, fromFile.Role);
        Assert.False(StartupOptions.ParseFile("--modo-servidor").PrivateNetwork);
        Assert.True(StartupOptions.None.Merge(fromFile).PrivateNetwork);
        Assert.True(fromFile.Merge(StartupOptions.None).PrivateNetwork);
        // Só abre a tela: pedir isso não instala nada nem muda configurações.
        Assert.False(StartupOptions.Parse(["--rede-privada"]).InstallTailscale);
    }
}
