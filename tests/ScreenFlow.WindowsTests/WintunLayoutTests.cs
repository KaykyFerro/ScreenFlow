using System.Runtime.InteropServices;
using ScreenFlow.Infrastructure.PrivateNetwork;
using Xunit;

namespace ScreenFlow.WindowsTests;

/// <summary>
/// (Rede privada) O que dá para conferir do Wintun sem criar adaptador: o tamanho das estruturas do IP Helper (um erro
/// aqui só apareceria como "parâmetro inválido" no Windows) e as recusas da wintun.dll (nunca carregar uma DLL que não é
/// a conferida). A criação do adaptador de verdade é coberta pelo autoteste, que precisa de administrador.
/// </summary>
public sealed class WintunLayoutTests
{
    [Fact]
    public void Ip_helper_structures_have_the_sizes_windows_expects_on_x64()
    {
        Assert.True(Environment.Is64BitProcess);
        Assert.Equal(80, AdapterAddressing.UnicastRowSize);   // MIB_UNICASTIPADDRESS_ROW
        Assert.Equal(168, AdapterAddressing.InterfaceRowSize); // MIB_IPINTERFACE_ROW
        Assert.Equal(32, Marshal.OffsetOf<AdapterAddressing.UnicastRow>(nameof(AdapterAddressing.UnicastRow.InterfaceLuid)).ToInt32()); // SOCKADDR_INET (28) + 4 de alinhamento
        Assert.Equal(40, Marshal.OffsetOf<AdapterAddressing.UnicastRow>(nameof(AdapterAddressing.UnicastRow.InterfaceIndex)).ToInt32());
        Assert.Equal(60, Marshal.OffsetOf<AdapterAddressing.UnicastRow>(nameof(AdapterAddressing.UnicastRow.OnLinkPrefixLength)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<AdapterAddressing.UnicastRow>(nameof(AdapterAddressing.UnicastRow.DadState)).ToInt32());
        Assert.Equal(152, Marshal.OffsetOf<AdapterAddressing.InterfaceRow>(nameof(AdapterAddressing.InterfaceRow.NlMtu)).ToInt32());
        Assert.Equal(144, Marshal.OffsetOf<AdapterAddressing.InterfaceRow>(nameof(AdapterAddressing.InterfaceRow.SitePrefixLength)).ToInt32());
    }

    [Fact]
    public void A_missing_dll_is_refused_with_a_reason()
        => Assert.NotNull(WintunAdapter.Check(Path.Combine(Path.GetTempPath(), "nao-existe-" + Guid.NewGuid().ToString("N"), "wintun.dll")));

    [Fact]
    public void A_relative_path_is_refused_by_the_inspector()
        => Assert.Equal("Caminho da wintun.dll precisa ser absoluto.", WintunNative.Inspect("wintun.dll"));

    [Fact]
    public void A_file_with_a_different_hash_is_refused_even_if_it_is_named_wintun_dll()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sf-wintun-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            var fake = Path.Combine(folder, "wintun.dll");
            File.WriteAllBytes(fake, [1, 2, 3, 4]);
            Assert.Contains("SHA-256", WintunNative.Inspect(fake));
            Assert.Throws<WintunUnavailableException>(() => WintunNative.EnsureLoaded(fake));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData(0x10000u)]      // abaixo do mínimo (128 KiB)
    [InlineData(0x30000u)]      // não é potência de dois
    [InlineData(0x8000000u)]    // acima do máximo (64 MiB)
    public void The_session_ring_must_be_a_power_of_two_inside_the_documented_range(uint capacity)
        => Assert.Throws<ArgumentOutOfRangeException>(() => WintunAdapter.Create(new WintunOptions("ScreenFlow Teste", Guid.NewGuid(), System.Net.IPAddress.Parse("10.231.88.1"), 24) { RingCapacity = capacity }));
}
