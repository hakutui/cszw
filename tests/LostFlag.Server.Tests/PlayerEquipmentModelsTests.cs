using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PlayerEquipmentModelsTests
{
    [Fact]
    public void EquipmentDeltaRemovesConsumedMirrorsFromNativeClientCache()
    {
        var time = DateTimeOffset.UtcNow;
        var target = new PlayerEquipmentRecord(12, 21001, 0, 1, 0, 1, time);
        var protectedMirror = new PlayerEquipmentRecord(8, 11001, 1, 1, 0, 0, time);
        var consumed = new PlayerEquipmentRecord(7, 21001, 0, 1, 0, 0, time);
        var changes = PlayerEquipmentProtocolProjection.BuildDelta([target, protectedMirror], [consumed]);
        var cache = new Dictionary<string, string> { ["7"] = "1", ["8"] = "2", ["12"] = "1" };
        foreach (var row in changes)
        {
            var id = row!["auth_id"]!.GetValue<string>();
            var status = row["status"]!.GetValue<string>();
            if (status == "0") cache.Remove(id);
            else cache[id] = status;
        }

        Assert.Equal(new[] { "12", "8" }, cache.Keys.Order());
        Assert.Equal("1", cache["12"]);
        Assert.Equal("2", cache["8"]);
        Assert.Equal(3, changes.Count);
        Assert.Equal("1", changes.Single(row => row!["auth_id"]!.GetValue<string>() == "12")!
            ["extended_count"]!.GetValue<string>());
        Assert.Equal(0, consumed.Status);
    }

    [Fact]
    public void EquipmentEnhancementDeltaDoesNotSerializeTheRemainingInventory()
    {
        var time = DateTimeOffset.UtcNow;
        var target = new PlayerEquipmentRecord(12, 21001, 0, 2, 24, 0, time);
        var consumed = new PlayerEquipmentRecord(7, 21001, 0, 1, 0, 0, time);
        var remaining = Enumerable.Range(100, 5000)
            .Select(authId => new PlayerEquipmentRecord(authId, 11001, 0, 1, 0, 0, time))
            .ToArray();

        var fullChanges = PlayerEquipmentProtocolProjection.BuildDelta(
            remaining.Append(target).ToArray(),
            [consumed]);
        var changes = PlayerEquipmentProtocolProjection.BuildDelta(target, [consumed]);

        Assert.Equal(5002, fullChanges.Count);
        Assert.True(fullChanges.ToJsonString().Length > 262144);
        Assert.Equal(2, changes.Count);
        Assert.InRange(changes.ToJsonString().Length, 1, 262144);
        Assert.Equal("12", changes[0]!["auth_id"]!.GetValue<string>());
        Assert.Equal("2", changes[0]!["level"]!.GetValue<string>());
        Assert.Equal("7", changes[1]!["auth_id"]!.GetValue<string>());
        Assert.Equal("0", changes[1]!["status"]!.GetValue<string>());
        Assert.DoesNotContain(
            changes,
            row => row is not null && remaining.Any(item =>
                item.AuthId.ToString(CultureInfo.InvariantCulture) == row["auth_id"]!.GetValue<string>()));
    }

    [Fact]
    public void EquipmentDeltaAtTheMaterialLimitFitsTheStoredResponseLimit()
    {
        var time = DateTimeOffset.UnixEpoch;
        var target = new PlayerEquipmentRecord(int.MaxValue, 31001, 0, 50, int.MaxValue, 4, time);
        var consumed = Enumerable.Range(1, PlayerEquipmentEnhancementPolicy.MaximumMaterialCount)
            .Select(offset => target with { AuthId = int.MaxValue - offset })
            .ToArray();
        var response = new JsonObject
        {
            ["user_equipments"] = PlayerEquipmentProtocolProjection.BuildDelta(target, consumed),
            ["user_ornaments"] = new JsonArray(),
            ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(
                new[] { 12001, 22001, 32001, 13001, 23001, 33001 }
                    .Select(id => new PlayerGrowthEquipmentRecord(id, int.MaxValue)).ToArray())
        };

        Assert.Equal(501, response["user_equipments"]!.AsArray().Count);
        Assert.InRange(response.ToJsonString().Length, 1, 262144);
    }

    [Fact]
    public void EquipmentUsageErrorsExplainSupportReferencesInChinese()
    {
        string[] errors =
        [
            PlayerEquipmentSalePolicy.BuildFailureResponse(PlayerEquipmentSaleStatus.Equipped),
            PlayerEquipmentWarehousePolicy.BuildFailureResponse(PlayerEquipmentWarehouseStatus.Equipped),
            PlayerEquipmentEnhancementPolicy.BuildFailureResponse(PlayerEquipmentEnhancementStatus.MaterialEquipped),
            PlayerEquipmentExtensionPolicy.BuildFailureResponse(PlayerEquipmentExtensionStatus.MaterialEquipped)
        ];
        Assert.All(errors, json =>
            Assert.Contains("编队或支援", JsonNode.Parse(json)!["mes"]!.GetValue<string>()));
    }

    [Fact]
    public void ProtocolProjectionUsesStableAuthIdsAndNativeEquipmentShape()
    {
        var gotAt = new DateTimeOffset(2026, 8, 27, 6, 0, 0, TimeSpan.Zero);

        var projection = PlayerEquipmentProtocolProjection.Build(
        [
            new PlayerEquipmentRecord(12, 21001, 0, 1, 0, 0, gotAt),
            new PlayerEquipmentRecord(7, 11001, 0, 1, 0, 0, gotAt)
        ]);

        Assert.Equal(2, projection.Count);
        var first = projection[0]!.AsObject();
        Assert.Equal("7", first["auth_id"]!.GetValue<string>());
        Assert.Equal("11001", first["equipment_id"]!.GetValue<string>());
        Assert.Equal("1", first["status"]!.GetValue<string>());
        Assert.Equal("1", first["level"]!.GetValue<string>());
        Assert.Equal("0", first["exp"]!.GetValue<string>());
        Assert.Equal("0", first["extended_count"]!.GetValue<string>());
        Assert.Empty(first["ornaments"]!.AsArray());
        Assert.Empty(first["skills"]!.AsArray());
        Assert.Equal("0", first["additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal("0", first["additional_parameters"]!["attack"]!.GetValue<string>());
        Assert.Equal("0", first["equipment_additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal("0", first["equipment_additional_parameters"]!["attack"]!.GetValue<string>());
        Assert.Equal("12", projection[1]!["auth_id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0, "1")]
    [InlineData(1, "2")]
    public void NativeEquipmentStatusPreservesOwnedMirrorsAndProtection(int storedStatus, string nativeStatus)
    {
        var equipment = new PlayerEquipmentRecord(7, 11001, storedStatus, 1, 0, 0, DateTimeOffset.UtcNow);
        Assert.Equal(nativeStatus, PlayerEquipmentProtocolProjection.Build(equipment)["status"]!.GetValue<string>());
        var warehouse = Assert.Single(PlayerEquipmentProtocolProjection.BuildWarehouse(42, 1, [equipment]));
        Assert.Equal(nativeStatus, warehouse!["status"]!.GetValue<string>());
        Assert.Equal(storedStatus, equipment.Status);
    }

    [Fact]
    public void LocalLockRuleHasAnExplicitRevisionAndBinaryProjection()
    {
        Assert.Equal("lostflag-equipment-lock-local/v1", PlayerEquipmentLockPolicy.LocalRuleRevision);
        Assert.Equal(0, PlayerEquipmentLockPolicy.ToStatus(isLocked: false));
        Assert.Equal(1, PlayerEquipmentLockPolicy.ToStatus(isLocked: true));
        var failure = JsonNode.Parse(
            PlayerEquipmentLockPolicy.BuildNotOwnedFailureResponse())!.AsObject();
        Assert.Equal("equipment_not_owned", failure["code"]!.GetValue<string>());
        Assert.Contains("未找到该装备", failure["mes"]!.GetValue<string>());
    }

    [Fact]
    public void LockCommandRejectsMissingSessionAndTimestamp()
    {
        var valid = new PlayerEquipmentLockCommand(
            1,
            "access-token",
            "session-id",
            "device-uuid",
            7,
            true,
            "equipment-lock-fingerprint",
            new DateTimeOffset(2026, 8, 28, 0, 0, 0, TimeSpan.Zero),
            _ => "{}",
            "equipment-lock-model-test");

        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentLockPolicy.Validate(valid with { SessionId = string.Empty }));
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentLockPolicy.Validate(valid with { RequestedAtUtc = default }));
    }

    [Fact]
    public void LocalSaleRuleUsesCanonicalSelectionAndOnlySupportsOrdinaryEquipment()
    {
        Assert.Equal(
            "lostflag-equipment-sale-master-57701/v1",
            PlayerEquipmentSalePolicy.LocalRuleRevision);
        Assert.Equal(
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([9, 3, 5]),
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([3, 5, 9]));
        Assert.True(PlayerEquipmentSalePolicy.IsSupported(
            new PlayerEquipmentSalePrice(11_001, 1, 1000)));
        Assert.False(PlayerEquipmentSalePolicy.IsSupported(
            new PlayerEquipmentSalePrice(91_001, 2, 200)));
        Assert.True(PlayerEquipmentSalePolicy.IsSaleableState(
            new PlayerEquipmentRecord(1, 11_001, 0, 1, 0, 0, DateTimeOffset.UtcNow)));
        Assert.True(PlayerEquipmentSalePolicy.IsSaleableState(
            new PlayerEquipmentRecord(1, 11_001, 0, 2, 24, 0, DateTimeOffset.UtcNow)));
        Assert.True(PlayerEquipmentSalePolicy.IsSaleableState(
            new PlayerEquipmentRecord(1, 11_001, 0, 10, 888, 1, DateTimeOffset.UtcNow)));
        Assert.False(PlayerEquipmentSalePolicy.IsSaleableState(
            new PlayerEquipmentRecord(1, 11_001, 0, 0, 0, 0, DateTimeOffset.UtcNow)));
    }

    [Theory]
    [InlineData(PlayerEquipmentSaleStatus.NotOwned, "equipment_sale_not_owned")]
    [InlineData(PlayerEquipmentSaleStatus.Locked, "equipment_sale_locked")]
    [InlineData(PlayerEquipmentSaleStatus.Equipped, "equipment_sale_equipped")]
    [InlineData(PlayerEquipmentSaleStatus.UnsupportedState, "equipment_sale_state_unsupported")]
    [InlineData(PlayerEquipmentSaleStatus.UnsupportedEquipment, "equipment_sale_master_unsupported")]
    public void SaleFailuresRoundTripThroughPersistentOperationCodes(
        PlayerEquipmentSaleStatus expectedStatus,
        string expectedCode)
    {
        var response = JsonNode.Parse(
            PlayerEquipmentSalePolicy.BuildFailureResponse(expectedStatus))!.AsObject();

        Assert.Equal(expectedCode, response["code"]!.GetValue<string>());
        Assert.True(PlayerEquipmentSalePolicy.TryGetFailureStatus(
            expectedCode,
            out var actualStatus));
        Assert.Equal(expectedStatus, actualStatus);
    }

    [Fact]
    public void SaleCommandRejectsDuplicateAndUnsortedSelections()
    {
        var valid = new PlayerEquipmentSaleCommand(
            1,
            "access-token",
            "session-id",
            "device-uuid",
            [3, 5],
            PlayerEquipmentSalePolicy.BuildRequestFingerprint([3, 5]),
            new DateTimeOffset(2026, 8, 28, 0, 0, 0, TimeSpan.Zero),
            equipmentId => new PlayerEquipmentSalePrice(equipmentId, 1, 1000),
            _ => "{}",
            "equipment-sale-model-test");

        PlayerEquipmentSalePolicy.Validate(valid);
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentSalePolicy.Validate(valid with { AuthIds = [3, 3] }));
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentSalePolicy.Validate(valid with { AuthIds = [5, 3] }));
    }

    [Fact]
    public void EnhancementPolicySupportsCanonicalMultiMaterialRequestsAndLegacyReplay()
    {
        Assert.Equal(
            "lostflag-equipment-enhance-master-57701-levels/v2",
            PlayerEquipmentEnhancementPolicy.LocalRuleRevision);
        Assert.Equal(
            "lostflag-equipment-enhance-master-57701-levels/v1",
            PlayerEquipmentEnhancementPolicy.LegacyRuleRevision);
        Assert.Equal(1, PlayerEquipmentEnhancementPolicy.MinimumMaterialCount);
        Assert.Equal(500, PlayerEquipmentEnhancementPolicy.MaximumMaterialCount);
        Assert.True(PlayerEquipmentEnhancementPolicy.IsSupportedTarget(
            new PlayerEquipmentEnhancementMasterItem(11_001, 1, 1, 24)));
        Assert.True(PlayerEquipmentEnhancementPolicy.IsSupportedMaterial(
            new PlayerEquipmentEnhancementMasterItem(21_001, 1, 2, 90)));
        Assert.False(PlayerEquipmentEnhancementPolicy.IsSupportedTarget(
            new PlayerEquipmentEnhancementMasterItem(91_001, 2, 1, 24)));
        Assert.False(PlayerEquipmentEnhancementPolicy.IsSupportedMaterial(
            new PlayerEquipmentEnhancementMasterItem(11_002, 1, 1, 0)));
        Assert.True(PlayerEquipmentEnhancementPolicy.IsSupportedGrowthMaterial(
            new PlayerEquipmentEnhancementMasterItem(12_001, 2, 1, 40)));
        Assert.True(PlayerEquipmentEnhancementPolicy.IsSupportedGrowthMaterial(
            new PlayerEquipmentEnhancementMasterItem(22_001, 2, 2, 150)));
        Assert.True(PlayerEquipmentEnhancementPolicy.IsSupportedGrowthMaterial(
            new PlayerEquipmentEnhancementMasterItem(32_001, 2, 3, 500)));
        Assert.False(PlayerEquipmentEnhancementPolicy.IsSupportedGrowthMaterial(
            new PlayerEquipmentEnhancementMasterItem(13_001, 3, 1, 0)));
        Assert.StartsWith(
            PlayerEquipmentEnhancementPolicy.LegacyRuleRevision,
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [9]));
        Assert.StartsWith(
            PlayerEquipmentEnhancementPolicy.LocalRuleRevision,
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [9, 10]));
        Assert.Equal(
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [9, 10]),
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [10, 9]));
        Assert.Equal(
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [9, 10]),
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [9, 10], []));
        Assert.Equal(
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                7,
                [9],
                [
                    new PlayerEquipmentEnhancementGrowthRequest(12_001, 2),
                    new PlayerEquipmentEnhancementGrowthRequest(32_001, 1)
                ]),
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                7,
                [9],
                [
                    new PlayerEquipmentEnhancementGrowthRequest(32_001, 1),
                    new PlayerEquipmentEnhancementGrowthRequest(12_001, 2)
                ]));
        Assert.NotEqual(
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                7,
                [],
                [new PlayerEquipmentEnhancementGrowthRequest(12_001, 1)]),
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                7,
                [],
                [new PlayerEquipmentEnhancementGrowthRequest(12_001, 2)]));
    }

    [Theory]
    [InlineData(PlayerEquipmentEnhancementStatus.NotOwned, "equipment_enhance_not_owned")]
    [InlineData(PlayerEquipmentEnhancementStatus.InWarehouse, "equipment_enhance_in_warehouse")]
    [InlineData(PlayerEquipmentEnhancementStatus.MaterialLocked, "equipment_enhance_material_locked")]
    [InlineData(PlayerEquipmentEnhancementStatus.MaterialEquipped, "equipment_enhance_material_equipped")]
    [InlineData(PlayerEquipmentEnhancementStatus.UnsupportedTargetState, "equipment_enhance_target_state_unsupported")]
    [InlineData(PlayerEquipmentEnhancementStatus.TargetAtLevelCap, "equipment_enhance_target_at_cap")]
    [InlineData(PlayerEquipmentEnhancementStatus.UnsupportedMaterialState, "equipment_enhance_material_state_unsupported")]
    [InlineData(PlayerEquipmentEnhancementStatus.UnsupportedEquipment, "equipment_enhance_master_unsupported")]
    [InlineData(PlayerEquipmentEnhancementStatus.UnsupportedGrowthEquipment, "equipment_enhance_growth_unsupported")]
    [InlineData(PlayerEquipmentEnhancementStatus.InsufficientGrowthEquipment, "equipment_enhance_growth_insufficient")]
    public void EnhancementFailuresRoundTripThroughPersistentOperationCodes(
        PlayerEquipmentEnhancementStatus expectedStatus,
        string expectedCode)
    {
        var response = JsonNode.Parse(
            PlayerEquipmentEnhancementPolicy.BuildFailureResponse(expectedStatus))!.AsObject();

        Assert.Equal(expectedCode, response["code"]!.GetValue<string>());
        Assert.True(PlayerEquipmentEnhancementPolicy.TryGetFailureStatus(
            expectedCode,
            out var actualStatus));
        Assert.Equal(expectedStatus, actualStatus);
    }

    [Fact]
    public void StoredEnhancementFailurePreservesAnUnknownHistoricalCodeAndMessage()
    {
        var exception = EquipmentFlowService.EnhancementFailure(
            new PlayerEquipmentEnhancementResult(
                PlayerEquipmentEnhancementStatus.StoredFailure,
                null,
                "{\"code\":\"legacy_equipment_failure\",\"mes\":\"旧版错误文案。\"}",
                "legacy_equipment_failure"));

        Assert.Equal("legacy_equipment_failure", exception.Code);
        Assert.Equal("旧版错误文案。", exception.Message);
    }

    [Theory]
    [InlineData("{", "legacy_equipment_failure")]
    [InlineData("[]", "legacy_equipment_failure")]
    [InlineData("{\"code\":\"legacy_equipment_failure\"}", "legacy_equipment_failure")]
    [InlineData("{\"code\":\"other\",\"mes\":\"旧版错误文案。\"}", "legacy_equipment_failure")]
    [InlineData("{\"code\":\"legacy_equipment_failure\",\"mes\":\"\"}", "legacy_equipment_failure")]
    public void StoredEnhancementFailureRejectsMalformedOrInconsistentSnapshots(
        string responseJson,
        string errorCode)
    {
        Assert.Throws<InvalidOperationException>(() =>
            EquipmentFlowService.EnhancementFailure(
                new PlayerEquipmentEnhancementResult(
                    PlayerEquipmentEnhancementStatus.StoredFailure,
                    null,
                    responseJson,
                    errorCode)));
    }

    [Fact]
    public void ExtensionPolicyUsesCanonicalMaterialsAndExplicitLocalRule()
    {
        Assert.Equal(
            "lostflag-equipment-extend-local/v1",
            PlayerEquipmentExtensionPolicy.LocalRuleRevision);
        var target = new PlayerEquipmentExtensionMasterItem(31_001, 1, 3);
        Assert.True(PlayerEquipmentExtensionPolicy.IsSupportedTarget(target));
        Assert.True(PlayerEquipmentExtensionPolicy.IsSameEquipmentMaterial(
            target,
            new PlayerEquipmentExtensionMasterItem(31_001, 1, 3)));
        Assert.False(PlayerEquipmentExtensionPolicy.IsSameEquipmentMaterial(
            target,
            new PlayerEquipmentExtensionMasterItem(31_002, 1, 3)));
        Assert.True(PlayerEquipmentExtensionPolicy.IsCompatibleGrowthMaterial(
            target,
            new PlayerEquipmentExtensionMasterItem(33_001, 3, 3)));
        Assert.False(PlayerEquipmentExtensionPolicy.IsCompatibleGrowthMaterial(
            target,
            new PlayerEquipmentExtensionMasterItem(23_001, 3, 2)));

        var first = PlayerEquipmentExtensionPolicy.BuildRequestFingerprint(
            7,
            [9, 10],
            2,
            [new PlayerEquipmentExtensionGrowthRequest(13_001, 2)]);
        var reordered = PlayerEquipmentExtensionPolicy.BuildRequestFingerprint(
            7,
            [10, 9],
            2,
            [new PlayerEquipmentExtensionGrowthRequest(13_001, 2)]);
        Assert.Equal(first, reordered);
        Assert.StartsWith(PlayerEquipmentExtensionPolicy.LocalRuleRevision, first);
    }

    [Theory]
    [InlineData(PlayerEquipmentExtensionStatus.NotOwned, "equipment_extend_not_owned")]
    [InlineData(PlayerEquipmentExtensionStatus.WrongNormalMaterial, "equipment_extend_material_mismatch")]
    [InlineData(PlayerEquipmentExtensionStatus.GrowthMaterialMismatch, "equipment_extend_growth_mismatch")]
    [InlineData(PlayerEquipmentExtensionStatus.GrowthMaterialInsufficient, "equipment_extend_growth_insufficient")]
    [InlineData(PlayerEquipmentExtensionStatus.MaterialCountMismatch, "equipment_extend_material_count_mismatch")]
    [InlineData(PlayerEquipmentExtensionStatus.GrowthMaterialRequired, "equipment_extend_growth_required")]
    public void ExtensionFailuresRoundTripThroughPersistentOperationCodes(
        PlayerEquipmentExtensionStatus expectedStatus,
        string expectedCode)
    {
        var response = JsonNode.Parse(
            PlayerEquipmentExtensionPolicy.BuildFailureResponse(expectedStatus))!.AsObject();

        Assert.Equal(expectedCode, response["code"]!.GetValue<string>());
        Assert.True(PlayerEquipmentExtensionPolicy.TryGetFailureStatus(
            expectedCode,
            out var actualStatus));
        Assert.Equal(expectedStatus, actualStatus);
    }

    [Fact]
    public void GrowthEquipmentProjectionKeepsZeroBalanceForClientRemoval()
    {
        var projection = PlayerGrowthEquipmentProtocolProjection.Build(
        [
            new PlayerGrowthEquipmentRecord(33_001, 0),
            new PlayerGrowthEquipmentRecord(13_001, 5)
        ]);

        Assert.Equal("13001", projection[0]!["equipment_id"]!.GetValue<string>());
        Assert.Equal("5", projection[0]!["num"]!.GetValue<string>());
        Assert.Equal("33001", projection[1]!["equipment_id"]!.GetValue<string>());
        Assert.Equal("0", projection[1]!["num"]!.GetValue<string>());
    }

    [Fact]
    public void EnhancementCommandRejectsUnsupportedSelections()
    {
        var valid = new PlayerEquipmentEnhancementCommand(
            1,
            "access-token",
            "session-id",
            "device-uuid",
            7,
            [9],
            PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(7, [9]),
            new DateTimeOffset(2026, 8, 31, 0, 0, 0, TimeSpan.Zero),
            equipmentId => new PlayerEquipmentEnhancementMasterItem(
                equipmentId,
                1,
                1,
                24),
            (_, _, _) => EquipmentEnhancementRuleResolution.UnsupportedEquipment,
            _ => "{}",
            "equipment-enhancement-model-test");

        PlayerEquipmentEnhancementPolicy.Validate(valid);
        var growthOnly = valid with
        {
            MaterialAuthIds = [],
            GrowthMaterials = [new PlayerEquipmentEnhancementGrowthRequest(12_001, 1)],
            RequestFingerprint = PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                7,
                [],
                [new PlayerEquipmentEnhancementGrowthRequest(12_001, 1)])
        };
        PlayerEquipmentEnhancementPolicy.Validate(growthOnly);
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentEnhancementPolicy.Validate(valid with { MaterialAuthIds = [] }));
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentEnhancementPolicy.Validate(valid with { MaterialAuthIds = [9, 9] }));
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentEnhancementPolicy.Validate(valid with { MaterialAuthIds = [10, 9] }));
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentEnhancementPolicy.Validate(valid with { MaterialAuthIds = [7] }));
        Assert.Throws<ArgumentException>(() => PlayerEquipmentEnhancementPolicy.Validate(
            growthOnly with
            {
                GrowthMaterials =
                [
                    new PlayerEquipmentEnhancementGrowthRequest(12_001, 1),
                    new PlayerEquipmentEnhancementGrowthRequest(12_001, 2)
                ]
            }));
        Assert.Throws<ArgumentException>(() => PlayerEquipmentEnhancementPolicy.Validate(
            growthOnly with
            {
                GrowthMaterials =
                [
                    new PlayerEquipmentEnhancementGrowthRequest(32_001, 1),
                    new PlayerEquipmentEnhancementGrowthRequest(12_001, 1)
                ]
            }));
        PlayerEquipmentEnhancementPolicy.Validate(
            growthOnly with
            {
                GrowthMaterials = [new PlayerEquipmentEnhancementGrowthRequest(12_001, int.MaxValue)]
            });
    }

    [Fact]
    public void WarehouseRuleUsesCanonicalIdsAndRejectsDuplicateSelections()
    {
        var requestedAt = new DateTimeOffset(2026, 8, 28, 1, 0, 0, TimeSpan.Zero);
        var valid = new PlayerEquipmentWarehouseCommand(
            1,
            "access-token",
            "session-id",
            "device-uuid",
            1,
            [9, 3],
            TakeOut: false,
            PlayerEquipmentWarehousePolicy.BuildRequestFingerprint(1, [9, 3], takeOut: false),
            requestedAt,
            _ => "{}",
            "warehouse-model-test");

        PlayerEquipmentWarehousePolicy.Validate(valid);
        Assert.Equal(
            PlayerEquipmentWarehousePolicy.BuildRequestFingerprint(1, [9, 3], takeOut: false),
            PlayerEquipmentWarehousePolicy.BuildRequestFingerprint(1, [3, 9], takeOut: false));
        Assert.NotEqual(
            PlayerEquipmentWarehousePolicy.BuildRequestFingerprint(1, [3, 9], takeOut: false),
            PlayerEquipmentWarehousePolicy.BuildRequestFingerprint(1, [3, 9], takeOut: true));
        Assert.Throws<ArgumentException>(
            () => PlayerEquipmentWarehousePolicy.Validate(valid with { AuthIds = [3, 3] }));
    }

    [Fact]
    public void WarehouseProjectionMatchesTheNativeWarehouseEquipmentShape()
    {
        var equipment = new PlayerEquipmentRecord(
            7,
            11_001,
            1,
            4,
            120,
            2,
            DateTimeOffset.UtcNow,
            WarehouseId: 1);

        var projection = Assert.IsType<JsonObject>(
            Assert.Single(PlayerEquipmentProtocolProjection.BuildWarehouse(42, 1, [equipment])));

        Assert.Equal(42L, projection["user_id"]!.GetValue<long>());
        Assert.Equal("1", projection["warehouse_id"]!.GetValue<string>());
        Assert.Equal("7", projection["auth_id"]!.GetValue<string>());
        Assert.Equal("11001", projection["equipment_id"]!.GetValue<string>());
        Assert.Equal("2", projection["status"]!.GetValue<string>());
        Assert.Equal("4", projection["level"]!.GetValue<string>());
        Assert.Equal("120", projection["exp"]!.GetValue<string>());
        Assert.Equal("2", projection["extended_count"]!.GetValue<string>());
        Assert.Empty(projection["skills"]!.AsArray());
        Assert.Null(projection["ornaments"]);
        Assert.Null(projection["equipment_additional_parameters"]);
    }

    [Fact]
    public void WarehouseProjectionPreservesLongUserIds()
    {
        const long userId = (long)int.MaxValue + 1;
        var equipment = new PlayerEquipmentRecord(
            7,
            11_001,
            1,
            1,
            0,
            0,
            DateTimeOffset.UtcNow,
            WarehouseId: 1);

        var projection = Assert.IsType<JsonObject>(
            Assert.Single(PlayerEquipmentProtocolProjection.BuildWarehouse(userId, 1, [equipment])));

        Assert.Equal(userId, projection["user_id"]!.GetValue<long>());
    }

    [Theory]
    [InlineData(PlayerEquipmentWarehouseStatus.NotOwned, "warehouse_equipment_not_owned")]
    [InlineData(PlayerEquipmentWarehouseStatus.AlreadyStored, "warehouse_equipment_already_stored")]
    [InlineData(PlayerEquipmentWarehouseStatus.NotStored, "warehouse_equipment_not_stored")]
    [InlineData(PlayerEquipmentWarehouseStatus.Equipped, "warehouse_equipment_equipped")]
    public void WarehouseFailuresRoundTripThroughPersistentOperationCodes(
        PlayerEquipmentWarehouseStatus expectedStatus,
        string expectedCode)
    {
        var response = JsonNode.Parse(
            PlayerEquipmentWarehousePolicy.BuildFailureResponse(expectedStatus))!.AsObject();

        Assert.Equal(expectedCode, response["code"]!.GetValue<string>());
        Assert.True(PlayerEquipmentWarehousePolicy.TryGetFailureStatus(
            expectedCode,
            out var actualStatus));
        Assert.Equal(expectedStatus, actualStatus);
    }
}
