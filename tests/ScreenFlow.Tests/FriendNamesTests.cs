using ScreenFlow.Core.Room;
using Xunit;

namespace ScreenFlow.Tests;

/// <summary>(1.7.0) Pedido de amizade com o nome de outra pessoa: nomes que se confundem na tela.</summary>
public sealed class FriendNamesTests
{
    [Theory]
    [InlineData("Kayky", "kayky")]
    [InlineData("Kayky", "  Kayky  ")]
    [InlineData("João Pedro", "joao  pedro")]
    [InlineData("Kayky", "Kayky​")] // caractere invisível
    [InlineData("Kayky", "Kaykу")] // "у" cirílico
    [InlineData("Paola", "Раоla")] // "Р" e "а" cirílicos
    [InlineData("Bruno", "Brun0")]
    [InlineData("Lia", "L1a")]
    [InlineData("Ana_Paula", "ana paula")]
    public void SameLookingNames(string first, string second) => Assert.True(FriendNames.LookAlike(first, second));

    [Theory]
    [InlineData("Kayky", "Kayk")]
    [InlineData("Ana", "Anna")]
    [InlineData("", "")]
    [InlineData(null, "Ana")]
    public void DifferentNames(string? first, string second) => Assert.False(FriendNames.LookAlike(first, second));
}
