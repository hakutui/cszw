using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class InventoryStateProjectionTests
{
    [Fact]
    public void MutationProjectionClearsExhaustedStacksWithoutDuplicates()
    {
        var rows = PlayerProtocolProjection.BuildUserItems(
            new PlayerAssetBalances(0, 0, 0, [new(4000601, 10), new(30000006, 0)]),
            [4000601, 30000006, 30000006]);
        Assert.Equal(2, rows.Count);
        Assert.Equal("10", rows[0]!["item_num"]!.GetValue<string>());
        Assert.Equal("4000601", rows[0]!["item_id"]!.GetValue<string>());
        Assert.Equal("0", rows[1]!["item_num"]!.GetValue<string>());
        Assert.Equal("30000006", rows[1]!["item_id"]!.GetValue<string>());
    }
}
