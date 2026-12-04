using ScreenFlow.Core.Room;
using ScreenFlow.Core.Settings;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.1) O app igual à prévia: a transmissão dentro da chamada por padrão e os cargos da lista de membros.</summary>
public class LayoutPreviewTests
{
    [Fact]
    public void StreamsOpenInsideTheCallByDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"screenflow-settings-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            Assert.False(store.Current.PlayerInOwnWindow);
            store.Current.PlayerInOwnWindow = true;
            store.Save();
            Assert.True(new SettingsStore(path).Current.PlayerInOwnWindow);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PreviewRulesGroupPeopleByTheirHighestRole()
    {
        var owner = Guid.NewGuid();
        var admin = Guid.NewGuid();
        var member = Guid.NewGuid();
        var rules = SpaceGovernanceState.Preview(owner,
            [new SpaceRole("admin", "Admin", 0x22D3EE, SpacePermissions.Governing, 20), new SpaceRole("mod", "Moderador", 0, SpacePermission.Kick, 10)],
            new Dictionary<Guid, IReadOnlyList<string>> { [admin] = ["mod", "admin"] });

        Assert.True(rules.IsOwner(owner));
        Assert.False(rules.IsOwner(admin));
        Assert.Equal("Admin", rules.RolesOf(admin)[0].Name);
        Assert.Equal(0x22D3EE, rules.ColorOf(admin));
        Assert.Empty(rules.RolesOf(member));
        Assert.True(rules.RankOf(owner) > rules.RankOf(admin));
        Assert.True(rules.RankOf(admin) > rules.RankOf(member));
    }
}
