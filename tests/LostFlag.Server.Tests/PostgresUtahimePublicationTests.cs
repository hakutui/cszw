using System.Text.Json;
using LostFlag.Server.Storage;
using Npgsql;
using NpgsqlTypes;
using Xunit;
namespace LostFlag.Server.Tests;
public sealed class PostgresUtahimePublicationTests
{
 [Fact]
 public async Task ExactConfigurationPublicationPreservesSchedulesAndDeploymentIdentity()
 {
  var evidence=Environment.GetEnvironmentVariable("LOSTFLAG_UTAHIME_EVIDENCE") ?? throw new InvalidOperationException("Explicit publication evidence required");
  await using var scope=await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
  await using var c=new NpgsqlConnection(scope.ConnectionString);await c.OpenAsync();
  using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(evidence,"online-state.json")));
  var db=doc.RootElement.GetProperty("database");
  // Isolated test only: seed exact historical configuration, then enable every
  // deployed trigger before testing the real publication transaction.
  await using(var cmd=new NpgsqlCommand("SET session_replication_role=replica;",c))await cmd.ExecuteNonQueryAsync();
  foreach(var pair in new[]{("activity_revisions","event_release_revisions"),("content_revisions","content_release_revisions"),("deployments","event_release_deployments"),("schedules","content_release_schedules")})
  {
   await using var cmd=new NpgsqlCommand($"INSERT INTO {pair.Item2} SELECT * FROM json_populate_recordset(NULL::{pair.Item2},CAST(@data AS json));",c);
   cmd.Parameters.AddWithValue("data",NpgsqlDbType.Text,db.GetProperty(pair.Item1).GetRawText());await cmd.ExecuteNonQueryAsync();
  }
  await using(var cmd=new NpgsqlCommand("SET session_replication_role=origin;",c))await cmd.ExecuteNonQueryAsync();
  async Task<string> Read(string sql){await using var cmd=new NpgsqlCommand(sql,c);return (await cmd.ExecuteScalarAsync())!.ToString()!;}
  var beforeSchedules=await Read("SELECT jsonb_agg(to_jsonb(s) ORDER BY revision_id)::text FROM content_release_schedules s;");
  var beforeDeployment=await Read("SELECT (to_jsonb(d)-'revision_id')::text FROM event_release_deployments d WHERE deployment_id='06f82cf6-4cd9-4622-8d82-bd0caa62180e';");
  await using(var cmd=new NpgsqlCommand(File.ReadAllText(Path.Combine(evidence,"publish.sql")),c))await cmd.ExecuteNonQueryAsync();
  Assert.Equal(beforeSchedules,await Read("SELECT jsonb_agg(to_jsonb(s) ORDER BY revision_id)::text FROM content_release_schedules s;"));
  Assert.Equal(beforeDeployment,await Read("SELECT (to_jsonb(d)-'revision_id')::text FROM event_release_deployments d WHERE deployment_id='06f82cf6-4cd9-4622-8d82-bd0caa62180e';"));
  Assert.Equal("17",await Read("SELECT cardinality(published_stage_ids)::text FROM event_release_revisions WHERE revision_id='7bfc7c52-0ea4-4c72-8b5c-00793d6db3ba';"));
  Assert.Equal("b912536b-761b-439f-b568-cbf11c9d6e72",await Read("SELECT revision_id::text FROM content_release_revisions WHERE content_state=40;"));
  Assert.Equal("2",await Read("SELECT count(*)::text FROM outbox_jobs WHERE job_key IN ('content-release:9b6c771f-c105-4dda-86a3-fb66b4bfe7e2:retired','content-release:b912536b-761b-439f-b568-cbf11c9d6e72:published');"));
  await using(var cmd=new NpgsqlCommand(File.ReadAllText(Path.Combine(evidence,"recover.sql")),c))await cmd.ExecuteNonQueryAsync();
  Assert.Equal("cc72f592-4936-47cc-ad75-8ff710c139f4",await Read("SELECT revision_id::text FROM content_release_revisions WHERE content_state=40;"));
  Assert.Equal(beforeSchedules,await Read("SELECT jsonb_agg(to_jsonb(s) ORDER BY revision_id)::text FROM content_release_schedules s;"));
  Assert.Equal("177",await Read("SELECT max(version)::text FROM schema_migrations;"));

 }
}
