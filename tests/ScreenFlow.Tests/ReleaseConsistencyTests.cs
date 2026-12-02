using System.Text.RegularExpressions;
using ScreenFlow.Core;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>
/// (1.5.0) "A versão em todos os lugares" e "as portas certas no firewall" eram conferências feitas na mão a cada
/// release, e esquecer um lugar só aparece no PC de quem instala. Aqui o CI confere que o projeto, o instalador, o app
/// e o servidor dizem a mesma versão, que o instalador libera cada porta que o app usa e que o repositório do GitHub
/// tem o mesmo nome em todo canto.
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

        // O app compilado carrega a versão do projeto (é o que a atualização pelo app compara com a do GitHub).
        var app = AppInfo.Version;
        Assert.Equal(Version.Parse(project), new Version(app.Major, app.Minor, app.Build));
    }

    [Fact]
    public void TheLinuxServerInstallerAndServiceAreForTheSameVersionOrNone()
    {
        var project = Match(Read("Directory.Build.props"), @"<Version[^>]*>(\d+\.\d+\.\d+)</Version>", "Directory.Build.props");
        foreach (var file in new[] { "deploy/linux/install-server.sh", "deploy/linux/screenflow-servidor.service" })
        {
            // Cada número x.y.z que aparece no cabeçalho do script ("servidor ScreenFlow 1.5.0") tem que ser o desta versão.
            foreach (Match mention in Regex.Matches(Read(file), @"ScreenFlow (\d+\.\d+\.\d+)"))
                Assert.True(mention.Groups[1].Value == project, $"{file} fala de ScreenFlow {mention.Groups[1].Value}, mas o projeto é {project}.");
        }
    }

    [Fact]
    public void TheInstallerOpensEveryPortTheAppUses()
    {
        var installer = Read("installer/ScreenFlow.iss");
        Assert.Equal(AppInfo.DefaultMediaPort.ToString(), Match(installer, @"#define MediaPort ""(\d+)""", "o instalador"));
        Assert.Equal(AppInfo.DefaultControlPort.ToString(), Match(installer, @"#define ControlPort ""(\d+)""", "o instalador"));
        Assert.Equal(AppInfo.DefaultDiscoveryPort.ToString(), Match(installer, @"#define DiscoveryPort ""(\d+)""", "o instalador"));
        Assert.Equal(AppInfo.DefaultFilePort.ToString(), Match(installer, @"#define FilePort ""(\d+)""", "o instalador"));

        // E cada porta tem a sua regra no script do firewall (a de arquivos é TCP; mídia e descoberta, UDP).
        Assert.Contains("protocol=UDP localport={#MediaPort}", installer);
        Assert.Contains("protocol=TCP localport={#ControlPort}", installer);
        Assert.Contains("protocol=UDP localport={#DiscoveryPort}", installer);
        Assert.Contains("protocol=TCP localport={#FilePort}", installer);
    }

    [Fact]
    public void ThePortsOfTheAppDoNotCollideWithEachOtherOrWithTheServer()
    {
        var ports = new (string Name, string Protocol, int Port)[]
        {
            ("mídia", "UDP", AppInfo.DefaultMediaPort), ("controle", "TCP", AppInfo.DefaultControlPort),
            ("sala e descoberta", "UDP", AppInfo.DefaultDiscoveryPort), ("arquivos", "TCP", AppInfo.DefaultFilePort),
            ("servidor controle", "TCP", AppInfo.DefaultServerControlPort), ("servidor mídia", "UDP", AppInfo.DefaultServerMediaPort),
            ("servidor sala", "UDP", AppInfo.DefaultServerRoomPort),
        };
        var duplicates = ports.GroupBy(p => (p.Protocol, p.Port)).Where(g => g.Count() > 1).Select(g => string.Join(" e ", g.Select(p => p.Name)));
        Assert.Empty(duplicates);
        Assert.All(ports, p => Assert.InRange(p.Port, 1024, 65535));

        // As configurações novas começam com as portas padrão e uma porta inválida volta para a padrão.
        var settings = new AppSettings { FilePort = 80 };
        settings.Normalize();
        Assert.Equal(AppInfo.DefaultFilePort, settings.FilePort);
    }

    [Fact]
    public void TheGitHubAddressUsesTheCurrentRepositoryNameEverywhere()
    {
        // O repositório mudou de nome: o endereço velho só funciona por redirecionamento e a API de releases (a da
        // atualização pelo app) não segue o redirecionamento do mesmo jeito. Nenhum arquivo de produção pode ter o antigo.
        var old = "SCREENFLOW-REMOTE";
        var places = new[] { "installer/ScreenFlow.iss", "deploy/linux/install-server.sh", "deploy/linux/screenflow-servidor.service" };
        foreach (var file in places) Assert.DoesNotContain(old, Read(file), StringComparison.Ordinal);
        Assert.Equal("ScreenFlow", AppInfo.GitHubRepository);
    }

    [Fact]
    public void EveryProjectOfTheSolutionIsBuiltAndTheTestsRunInTheWindowsPipeline()
    {
        var solution = Read("ScreenFlow.sln");
        foreach (var project in new[] { "ScreenFlow.App", "ScreenFlow.Core", "ScreenFlow.Infrastructure", "ScreenFlow.Server", "ScreenFlow.Tests", "ScreenFlow.WindowsTests" })
            Assert.Contains($"\"{project}\"", solution);
        var windows = Read(".github/workflows/windows-build.yml");
        Assert.Contains("dotnet test ScreenFlow.sln", windows);
        Assert.Contains("--autoteste", windows);
    }
}
