using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

// 客户端的出售界面把普通装备实例和成长素材（万华镜 / 写镜）放在同一次提交里：
// 前者按实例走 auth_ids，后者没有实例、按数量走 growth_equipment_info。勾素材时
// auth_ids 就是空数组，而服务端此前在三处都要求它非空：协议层、Policy.Validate、
// 以及 0023 迁移给 auth_ids_json 定的 CHECK 下限。这组用例把三处的新契约钉住。
public sealed class EquipmentSaleGrowthMaterialTests
{
    private static readonly DateTimeOffset RequestedAt =
        new(2026, 9, 23, 0, 0, 0, TimeSpan.Zero);

    private static PlayerEquipmentSaleCommand BuildCommand(
        IReadOnlyList<int> authIds,
        IReadOnlyList<PlayerGrowthEquipmentSaleRequest> growthEquipments) =>
        new(
            1,
            "access-token",
            "session-id",
            "device-uuid",
            authIds,
            PlayerEquipmentSalePolicy.BuildRequestFingerprint(authIds, growthEquipments),
            RequestedAt,
            equipmentId => new PlayerEquipmentSalePrice(equipmentId, 1, 1000),
            _ => "{}",
            "equipment-sale-growth-test")
        {
            GrowthEquipments = growthEquipments
        };

    [Fact]
    public void SaleAcceptsGrowthMaterialsWithoutAnyEquipmentInstance()
    {
        // 这正是实机报错的那一发：auth_ids 空、只勾了成长素材。
        PlayerEquipmentSalePolicy.Validate(
            BuildCommand([], [new PlayerGrowthEquipmentSaleRequest(12_001, 3)]));

        // 混选也要放行。
        PlayerEquipmentSalePolicy.Validate(
            BuildCommand([7], [new PlayerGrowthEquipmentSaleRequest(12_001, 1)]));

        // 只勾普通装备的老路径不受影响。
        PlayerEquipmentSalePolicy.Validate(BuildCommand([3, 5], []));
    }

    [Fact]
    public void SaleStillRejectsAnEmptySelection()
    {
        // 放开「auth_ids 必须非空」之后，唯一还该被拒的是两边都空。Validate 抛的是
        // ArgumentException，客户端看到的是 500 空白框，所以这条边界必须钉死。
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentSalePolicy.Validate(BuildCommand([], [])));
    }

    [Fact]
    public void SaleRejectsMalformedGrowthSelections()
    {
        var valid = BuildCommand([], [new PlayerGrowthEquipmentSaleRequest(12_001, 1)]);

        Assert.Throws<ArgumentException>(() => PlayerEquipmentSalePolicy.Validate(
            valid with
            {
                GrowthEquipments =
                [
                    new PlayerGrowthEquipmentSaleRequest(12_001, 1),
                    new PlayerGrowthEquipmentSaleRequest(12_001, 2)
                ]
            }));
        Assert.Throws<ArgumentException>(() => PlayerEquipmentSalePolicy.Validate(
            valid with
            {
                GrowthEquipments =
                [
                    new PlayerGrowthEquipmentSaleRequest(22_001, 1),
                    new PlayerGrowthEquipmentSaleRequest(12_001, 1)
                ]
            }));
        Assert.Throws<ArgumentException>(() => PlayerEquipmentSalePolicy.Validate(
            valid with
            {
                GrowthEquipments = [new PlayerGrowthEquipmentSaleRequest(12_001, 0)]
            }));
        Assert.Throws<ArgumentException>(() => PlayerEquipmentSalePolicy.Validate(
            valid with
            {
                GrowthEquipments = [new PlayerGrowthEquipmentSaleRequest(0, 1)]
            }));
    }

    [Fact]
    public void GrowthFingerprintKeepsTheOrdinaryOnlyDigestByteIdentical()
    {
        // 纯装备出售的指纹必须和加成长素材之前逐字节一致，否则线上 15 秒重放窗口里
        // 的在途单据会集体失配。
        Assert.Equal(
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([3, 5, 9]),
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([3, 5, 9], []));
        Assert.Equal(
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([9, 3, 5]),
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([3, 5, 9]));
    }

    [Fact]
    public void GrowthFingerprintSeparatesSelectionsThatShareTheirEquipmentInstances()
    {
        // 「先卖装备、再卖同一批装备 + 一堆万华镜」如果算出同一个指纹，第二发会被
        // 当成重放直接回放上一发的响应——素材不扣、金币不发，还看不出错。
        var ordinaryOnly = PlayerEquipmentSalePolicy.BuildRequestFingerprint([3, 5]);
        var withGrowth = PlayerEquipmentSalePolicy.BuildRequestFingerprint(
            [3, 5],
            [new PlayerGrowthEquipmentSaleRequest(12_001, 1)]);
        var withMoreGrowth = PlayerEquipmentSalePolicy.BuildRequestFingerprint(
            [3, 5],
            [new PlayerGrowthEquipmentSaleRequest(12_001, 2)]);
        var otherMaterial = PlayerEquipmentSalePolicy.BuildRequestFingerprint(
            [3, 5],
            [new PlayerGrowthEquipmentSaleRequest(22_001, 1)]);

        Assert.NotEqual(ordinaryOnly, withGrowth);
        Assert.NotEqual(withGrowth, withMoreGrowth);
        Assert.NotEqual(withGrowth, otherMaterial);

        // 素材的提交顺序不该影响指纹。
        Assert.Equal(
            PlayerEquipmentSalePolicy.BuildRequestFingerprint(
                [],
                [
                    new PlayerGrowthEquipmentSaleRequest(12_001, 1),
                    new PlayerGrowthEquipmentSaleRequest(22_001, 2)
                ]),
            PlayerEquipmentSalePolicy.BuildRequestFingerprint(
                [],
                [
                    new PlayerGrowthEquipmentSaleRequest(22_001, 2),
                    new PlayerGrowthEquipmentSaleRequest(12_001, 1)
                ]));
    }

    [Theory]
    [InlineData(12_001, 2)]
    [InlineData(22_001, 2)]
    [InlineData(32_001, 2)]
    [InlineData(13_001, 3)]
    [InlineData(23_001, 3)]
    [InlineData(33_001, 3)]
    public void GrowthSupportFollowsTheAssetWhitelist(int equipmentId, int equipmentType)
    {
        Assert.True(PlayerEquipmentSalePolicy.IsSupportedGrowth(
            new PlayerEquipmentSalePrice(equipmentId, equipmentType, 200)));

        // 同一条目走普通装备通道要被拒（EquipmentType 不是 1），反过来也一样。
        Assert.False(PlayerEquipmentSalePolicy.IsSupported(
            new PlayerEquipmentSalePrice(equipmentId, equipmentType, 200)));
    }

    [Fact]
    public void GrowthSupportRejectsEverythingOutsideTheWhitelist()
    {
        // 白名单外的成长类装备 ID：master 里有条目、也有售价，但资产层不认，
        // 放行会写出一条没人能扣回去的余额。
        Assert.False(PlayerEquipmentSalePolicy.IsSupportedGrowth(
            new PlayerEquipmentSalePrice(12_002, 2, 200)));
        // 普通装备冒充素材提交。
        Assert.False(PlayerEquipmentSalePolicy.IsSupportedGrowth(
            new PlayerEquipmentSalePrice(11_001, 1, 1000)));
        // master 没给售价。
        Assert.False(PlayerEquipmentSalePolicy.IsSupportedGrowth(
            new PlayerEquipmentSalePrice(12_001, 2, 0)));
    }

    [Theory]
    [InlineData(
        PlayerEquipmentSaleStatus.UnsupportedGrowthEquipment,
        "equipment_sale_growth_unsupported")]
    [InlineData(
        PlayerEquipmentSaleStatus.InsufficientGrowthEquipment,
        "equipment_sale_growth_insufficient")]
    public void GrowthFailuresRoundTripThroughPersistentOperationCodes(
        PlayerEquipmentSaleStatus expectedStatus,
        string expectedCode)
    {
        // 失败单据会落到 player_operations 里，重放时靠错误码还原状态。少登记一个
        // 就会在重放分支上变成 InvalidOperationException。
        var response = JsonNode.Parse(
            PlayerEquipmentSalePolicy.BuildFailureResponse(expectedStatus))!.AsObject();

        Assert.Equal(expectedCode, response["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(response["mes"]!.GetValue<string>()));
        Assert.True(PlayerEquipmentSalePolicy.TryGetFailureStatus(
            expectedCode,
            out var actualStatus));
        Assert.Equal(expectedStatus, actualStatus);
    }

    [Fact]
    public void SaleSettlementDefaultsItsGrowthProjectionsToEmpty()
    {
        // 纯装备出售的既有构造点一行没改，新字段必须自带空默认值，否则响应体里
        // user_growth_equipments 会变成 null，客户端 DTO 吃不下。
        var settlement = new PlayerEquipmentSaleSettlement(
            Guid.NewGuid(),
            1,
            [],
            [],
            1000,
            new PlayerAssetBalances(0, 0, 0, []),
            new PlayerAssetBalances(0, 1000, 0, []),
            RequestedAt);

        Assert.Empty(settlement.SoldGrowthEquipments);
        Assert.Empty(settlement.RemainingGrowthEquipments);
        Assert.Empty(PlayerGrowthEquipmentProtocolProjection.Build(
            settlement.RemainingGrowthEquipments));
    }

    [Fact]
    public void GrowthProjectionMatchesTheClientResponseContract()
    {
        // UserGrowthEquipmentResponseData 的两个字段都是 string，发成数字客户端
        // 反序列化会炸。
        var projection = PlayerGrowthEquipmentProtocolProjection.Build(
        [
            new PlayerGrowthEquipmentRecord(22_001, 4),
            new PlayerGrowthEquipmentRecord(12_001, 7)
        ]);

        Assert.Equal(2, projection.Count);
        Assert.Equal("12001", projection[0]!["equipment_id"]!.GetValue<string>());
        Assert.Equal("7", projection[0]!["num"]!.GetValue<string>());
        Assert.Equal("22001", projection[1]!["equipment_id"]!.GetValue<string>());
        Assert.Equal("4", projection[1]!["num"]!.GetValue<string>());
    }
}
