using Npgsql;

namespace LostFlag.Server.Application;

public sealed class ReleaseVersionRegistry(
    IConfiguration configuration,
    ReleaseManifestService manifestService)
{
    private readonly bool usePostgres = string.Equals(
        configuration["Storage:Provider"],
        "Postgres",
        StringComparison.OrdinalIgnoreCase);
    private readonly string? connectionString =
        configuration.GetConnectionString("LostFlag");

    public string ProviderName => usePostgres ? "Postgres" : "InMemory";

    public bool Initialized { get; private set; }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!usePostgres)
        {
            Initialized = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:LostFlag is required for the release registry.");
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var readiness = new NpgsqlCommand(
                         """
                         SELECT release_id, product_version, server_contract, client_version,
                                resource_version, localization_version, translation_revision,
                                activities_version, generated_at, registered_at
                         FROM release_versions LIMIT 0;
                         """,
                         connection))
        {
            await readiness.ExecuteNonQueryAsync(cancellationToken);
        }

        if (manifestService.Current is { } manifest)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var upsert = new NpgsqlCommand(
                """
                INSERT INTO release_versions (
                    release_id,
                    product_version,
                    server_contract,
                    client_version,
                    resource_version,
                    localization_version,
                    translation_revision,
                    activities_version,
                    generated_at)
                VALUES (
                    @release_id,
                    @product_version,
                    @server_contract,
                    @client_version,
                    @resource_version,
                    @localization_version,
                    @translation_revision,
                    @activities_version,
                    @generated_at)
                ON CONFLICT (release_id) DO UPDATE SET
                    product_version = EXCLUDED.product_version,
                    server_contract = EXCLUDED.server_contract,
                    client_version = EXCLUDED.client_version,
                    resource_version = EXCLUDED.resource_version,
                    localization_version = EXCLUDED.localization_version,
                    translation_revision = EXCLUDED.translation_revision,
                    activities_version = EXCLUDED.activities_version,
                    generated_at = EXCLUDED.generated_at;
                """,
                connection,
                transaction);
            upsert.Parameters.AddWithValue("release_id", manifest.ReleaseId);
            upsert.Parameters.AddWithValue("product_version", manifest.ProductVersion);
            upsert.Parameters.AddWithValue("server_contract", manifest.ServerContract);
            upsert.Parameters.AddWithValue("client_version", manifest.ClientVersion);
            upsert.Parameters.AddWithValue("resource_version", manifest.ResourceVersion);
            upsert.Parameters.AddWithValue(
                "localization_version",
                manifest.EffectiveTranslationRevision);
            upsert.Parameters.AddWithValue(
                "translation_revision",
                manifest.EffectiveTranslationRevision);
            upsert.Parameters.AddWithValue("activities_version", manifest.ActivitiesVersion);
            upsert.Parameters.AddWithValue("generated_at", manifest.GeneratedAt);
            await upsert.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        Initialized = true;
    }
}
