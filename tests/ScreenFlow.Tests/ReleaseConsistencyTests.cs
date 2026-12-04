using System.Text.RegularExpressions;
using ScreenFlow.Core;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// Confere a consistência da distribuição desktop Windows 1.6.0: versão, portas, repositório e projetos realmente
/// publicados. O servidor standalone Windows/Linux foi arquivado e não faz parte desta linha de release.
/// </summary>
public class ReleaseConsistencyTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ScreenFlow.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Não achei a raiz do repositório (ScreenFlow.sln) acima de " + AppContext.BaseDirectory);
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static string Match(string text, string pattern, string where)
    {
        var match = Regex.Match(text, pattern, RegexOptions.Multiline);
        Assert.True(match.Success, $"Não achei \"{pattern}\" em {where}.");
        return match.Groups[1].Value;
    }

    [Fact]
    public void ProjectInstallerAndAppSayTheSameVersion()
    {
        var project = Match(Read("Directory.Build.props"), @"<Version[^>]*>(\d+\.\d+\.\d+)</Version>", "Directory.Build.props");
        var installer = Match(Read("installer/ScreenFlow.iss"), @"#define MyAppVersion ""(\d+\.\d+\.\d+)""", "installer/ScreenFlow.iss");
        Assert.Equal(project, installer);

        var app = AppInfo.Version;
        Assert.Equal(Version.Parse(project), new Version(app.Major, app.Minor, app.Build));
    }

    [Fact]
    public void InstallerTurnsOnStartWithWindowsByDefaultWithTheSameValueTheAppWrites()
    {
        var installer = Read("installer/ScreenFlow.iss");
        // A tarefa vem marcada (sem "unchecked") e grava o mesmo valor do Perfil: o app em si abre na bandeja.
        var task = Match(installer, @"^(Name: ""autostart"".*)$", "as tarefas do instalador");
        Assert.DoesNotContain("unchecked", task);
        var entry = Match(installer, @"^(Root: HKCU; Subkey: ""Software\\Microsoft\\Windows\\CurrentVersion\\Run"".*)$", "o [Registry] do instalador");
        Assert.Contains($"ValueName: \"{WindowsStartup.ValueName}\"", entry);
        Assert.Contains("Tasks: autostart", entry);
        Assert.Contains($"\"\"{{app}}\\{{#MyAppExeName}}\"\" {WindowsStartup.TrayArgument}\"", entry);
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", WindowsStartup.RunKey);
        // O mesmo comando que o app grava, com o caminho no lugar de {app}\ScreenFlow.exe.
        Assert.Equal("\"C:\\Apps\\ScreenFlow\\ScreenFlow.exe\" --bandeja", WindowsStartup.Command(@"C:\Apps\ScreenFlow\ScreenFlow.exe"));
    }

    [Fact]
    public void DesktopInstallerOpensEveryPortTheAppUses()
    {
        var installer = Read("installer/ScreenFlow.iss");
        Assert.Equal(AppInfo.DefaultMediaPort.ToString(), Match(installer, @"#define MediaPort ""(\d+)""", "o instalador"));
        Assert.Equal(AppInfo.DefaultControlPort.ToString(), Match(installer, @"#define ControlPort ""(\d+)""", "o instalador"));
        Assert.Equal(AppInfo.DefaultDiscoveryPort.ToString(), Match(installer, @"#define DiscoveryPort ""(\d+)""", "o instalador"));
        Assert.Equal(AppInfo.DefaultFilePort.ToString(), Match(installer, @"#define FilePort ""(\d+)""", "o instalador"));

        Assert.Contains("protocol=UDP localport={#MediaPort}", installer);
        Assert.Contains("protocol=TCP localport={#ControlPort}", installer);
        Assert.Contains("protocol=UDP localport={#DiscoveryPort}", installer);
        Assert.Contains("protocol=TCP localport={#FilePort}", installer);
    }

    [Fact]
    public void DesktopPortsDoNotCollide()
    {
        var ports = new (string Name, string Protocol, int Port)[]
        {
            ("mídia", "UDP", AppInfo.DefaultMediaPort),
            ("controle", "TCP", AppInfo.DefaultControlPort),
            ("sala e descoberta", "UDP", AppInfo.DefaultDiscoveryPort),
            ("arquivos", "TCP", AppInfo.DefaultFilePort),
        };
        var duplicates = ports.GroupBy(p => (p.Protocol, p.Port)).Where(g => g.Count() > 1)
            .Select(g => string.Join(" e ", g.Select(p => p.Name)));
        Assert.Empty(duplicates);
        Assert.All(ports, p => Assert.InRange(p.Port, 1024, 65535));

        var settings = new AppSettings { FilePort = 80 };
        settings.Normalize();
        Assert.Equal(AppInfo.DefaultFilePort, settings.FilePort);
    }

    [Fact]
    public void TheGitHubAddressUsesTheCurrentRepositoryName()
    {
        var old = "SCREENFLOW-REMOTE";
        foreach (var file in new[] { "installer/ScreenFlow.iss" })
            Assert.DoesNotContain(old, Read(file), StringComparison.Ordinal);
        Assert.Equal("ScreenFlow", AppInfo.GitHubRepository);
    }

    [Fact]
    public void StandaloneServerIsBuiltButNotDistributedWithTheDesktopRelease()
    {
        var solution = Read("ScreenFlow.sln");
        Assert.Contains("\"ScreenFlow.App\"", solution);
        Assert.Contains("\"ScreenFlow.Core\"", solution);
        Assert.Contains("\"ScreenFlow.Infrastructure\"", solution);
        Assert.Contains("\"ScreenFlow.Tests\"", solution);
        Assert.Contains("\"ScreenFlow.WindowsTests\"", solution);
        Assert.Contains("\"ScreenFlow.Server\"", solution);

        Assert.True(File.Exists(Path.Combine(Root, "src/ScreenFlow.Server/ScreenFlow.Server.csproj")));
        Assert.False(File.Exists(Path.Combine(Root, "deploy/linux/install-server.sh")));
        Assert.False(File.Exists(Path.Combine(Root, ".github/workflows/server-build.yml")));

        var windows = Read(".github/workflows/windows-build.yml");
        Assert.Contains("dotnet test ScreenFlow.sln", windows);
        Assert.Contains("--autoteste", windows);
        Assert.Contains("dotnet publish src/ScreenFlow.App/ScreenFlow.App.csproj", windows);
        Assert.DoesNotContain("ScreenFlow-Servidor", windows);
        Assert.DoesNotContain("ScreenFlow.Server", windows);

        var release = Read(".github/workflows/release.yml");
        Assert.Contains("ScreenFlow-Setup-win-x64.exe", release);
        Assert.DoesNotContain("ScreenFlow-Servidor", release);
        Assert.DoesNotContain("ScreenFlow.Server", release);
    }
}
