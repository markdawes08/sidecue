using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sidecue.Application.Context;
using Sidecue.Core.Contracts;
using Sidecue.Infrastructure.Persistence;

namespace Sidecue.Infrastructure.Profiles;

internal static class ProfileJournal
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const string SelectVersions = """
        SELECT v.profile_id, v.id, v.version, CAST(v.behavior AS BLOB), CAST(v.note_template AS BLOB),
               CAST(v.followup_template AS BLOB), CAST(v.output_schema AS BLOB),
               CAST(v.live_settings_json AS BLOB), CAST(v.detailed_settings_json AS BLOB), v.created_utc
        FROM prompt_profile_versions v
        """;

    internal static AssistanceProfileVersion SaveVersion(SqliteConnection connection, AssistanceProfileId profileId,
        ProfileVersionId versionId, AssistanceProfileSettings settings, CancellationToken ct)
    {
        ValidateText(settings);
        string live = EncodeModel(settings.Live);
        string detailed = EncodeModel(settings.Detailed);
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AssistanceProfileVersion? existing = ReadVersionCore(connection, transaction, versionId);
            if (existing is not null)
            {
                if (existing.ProfileId != profileId || existing.Settings != settings)
                {
                    throw new InvalidOperationException("The profile version identity is already used for different settings.");
                }
                ct.ThrowIfCancellationRequested();
                return existing;
            }

            using SqliteCommand command = Command(connection, transaction,
                "INSERT INTO assistance_profiles (id) VALUES ($profile) ON CONFLICT (id) DO NOTHING;");
            command.Parameters.AddWithValue("$profile", Bytes(profileId.Value));
            command.ExecuteNonQuery();
            command.CommandText = "SELECT coalesce(max(version), 0) FROM prompt_profile_versions WHERE profile_id = $profile;";
            long previous = (long)command.ExecuteScalar()!;
            if (previous == long.MaxValue) throw new InvalidOperationException("The profile cannot accept another version.");
            long number = previous + 1;
            DateTimeOffset createdUtc = DateTimeOffset.UtcNow;
            command.CommandText = """
                INSERT INTO prompt_profile_versions
                    (id, profile_id, version, behavior, note_template, followup_template, output_schema,
                     live_settings_json, detailed_settings_json, created_utc)
                VALUES ($id, $profile, $version, CAST($behavior AS TEXT), CAST($note AS TEXT),
                        CAST($followup AS TEXT), CAST($schema AS TEXT), $live, $detailed, $created);
                """;
            command.Parameters.AddWithValue("$id", Bytes(versionId.Value));
            command.Parameters.AddWithValue("$version", number);
            command.Parameters.AddWithValue("$behavior", Utf8.GetBytes(settings.Behavior));
            command.Parameters.AddWithValue("$note", Utf8.GetBytes(settings.NoteTemplate));
            command.Parameters.AddWithValue("$followup", Utf8.GetBytes(settings.FollowUpTemplate));
            command.Parameters.AddWithValue("$schema", settings.OutputSchema is { } schema ? (object)Utf8.GetBytes(schema) : DBNull.Value);
            command.Parameters.AddWithValue("$live", live);
            command.Parameters.AddWithValue("$detailed", detailed);
            command.Parameters.AddWithValue("$created", createdUtc.UtcTicks);
            command.ExecuteNonQuery();
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return new AssistanceProfileVersion(profileId, versionId, number, settings, createdUtc);
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The profile version could not be saved. Recovery is required.");
        }
    }

    internal static bool SelectProfile(SqliteConnection connection, AssistanceProfileId profileId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            using SqliteCommand command = Command(connection, transaction, """
                INSERT INTO assistance_profile_selection (id, profile_id)
                SELECT 1, $profile WHERE EXISTS (SELECT 1 FROM prompt_profile_versions WHERE profile_id = $profile)
                ON CONFLICT (id) DO UPDATE SET profile_id = excluded.profile_id;
                """);
            command.Parameters.AddWithValue("$profile", Bytes(profileId.Value));
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("The requested profile does not exist.");
            }
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        catch (SqliteException)
        {
            throw new EncryptedDatabaseException("The profile selection could not be saved. Recovery is required.");
        }
    }

    internal static AssistanceProfileVersion? ReadSelected(SqliteConnection connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using SqliteCommand command = Command(connection, null, SelectVersions + """

                JOIN assistance_profile_selection s ON s.profile_id = v.profile_id
                WHERE s.id = 1 ORDER BY v.version DESC LIMIT 1;
                """);
            using SqliteDataReader row = command.ExecuteReader();
            AssistanceProfileVersion? result = row.Read() ? ReadRow(row) : null;
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (SqliteException) { throw InvalidStoredProfile(); }
    }

    internal static AssistanceProfileVersion? ReadVersion(SqliteConnection connection, ProfileVersionId versionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            AssistanceProfileVersion? result = ReadVersionCore(connection, null, versionId);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (SqliteException) { throw InvalidStoredProfile(); }
    }

    private static AssistanceProfileVersion? ReadVersionCore(
        SqliteConnection connection, SqliteTransaction? transaction, ProfileVersionId versionId)
    {
        using SqliteCommand command = Command(connection, transaction, SelectVersions + "\nWHERE v.id = $id;");
        command.Parameters.AddWithValue("$id", Bytes(versionId.Value));
        using SqliteDataReader row = command.ExecuteReader();
        return row.Read() ? ReadRow(row) : null;
    }

    private static AssistanceProfileVersion ReadRow(SqliteDataReader row)
    {
        try
        {
            var settings = new AssistanceProfileSettings(TextAt(row, 3), TextAt(row, 4), TextAt(row, 5),
                row.IsDBNull(6) ? null : TextAt(row, 6), DecodeModel(TextAt(row, 7)), DecodeModel(TextAt(row, 8)));
            return new AssistanceProfileVersion(new AssistanceProfileId(GuidAt(row, 0)), new ProfileVersionId(GuidAt(row, 1)),
                row.GetInt64(2), settings, new DateTimeOffset(row.GetInt64(9), TimeSpan.Zero));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or InvalidCastException
            or JsonException or FormatException or OverflowException)
        {
            throw InvalidStoredProfile();
        }
    }

    // Stable schema-4 payload: provider/configuration/model/capability IDs, input/output budget, context/output limits.
    private static string EncodeModel(AssistanceModelSettings model)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        writer.WriteStringValue(model.Generation.Provider.ProviderId);
        writer.WriteStringValue(model.Generation.Provider.ConfigurationVersion);
        writer.WriteStringValue(model.Generation.ModelId);
        writer.WriteStringValue(model.Generation.CapabilityVersion);
        writer.WriteNumberValue(model.Budget.InputTokens);
        writer.WriteNumberValue(model.Budget.OutputTokens);
        writer.WriteNumberValue(model.ContextLimit);
        writer.WriteNumberValue(model.OutputLimit);
        writer.WriteEndArray();
        writer.Flush();
        return Utf8.GetString(buffer.WrittenSpan);
    }

    private static AssistanceModelSettings DecodeModel(string value)
    {
        using JsonDocument document = JsonDocument.Parse(value);
        JsonElement values = document.RootElement;
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 8) throw InvalidStoredProfile();
        return new AssistanceModelSettings(
            new GenerationConfiguration(new ProviderConfigurationReference(values[0].GetString()!, values[1].GetString()!),
                values[2].GetString()!, values[3].GetString()!),
            new TokenBudget(values[4].GetInt32(), values[5].GetInt32()), values[6].GetInt32(), values[7].GetInt32());
    }

    private static void ValidateText(AssistanceProfileSettings settings)
    {
        try
        {
            _ = Utf8.GetByteCount(settings.Behavior);
            _ = Utf8.GetByteCount(settings.NoteTemplate);
            _ = Utf8.GetByteCount(settings.FollowUpTemplate);
            if (settings.OutputSchema is { } schema) _ = Utf8.GetByteCount(schema);
            foreach (AssistanceModelSettings model in new[] { settings.Live, settings.Detailed })
            {
                _ = Utf8.GetByteCount(model.Generation.Provider.ProviderId);
                _ = Utf8.GetByteCount(model.Generation.Provider.ConfigurationVersion);
                _ = Utf8.GetByteCount(model.Generation.ModelId);
                _ = Utf8.GetByteCount(model.Generation.CapabilityVersion);
            }
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("Profile content and configuration must contain valid Unicode.", nameof(settings));
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private static byte[] Bytes(Guid id) => id.ToByteArray(bigEndian: true);
    private static Guid GuidAt(SqliteDataReader row, int index) => new(row.GetFieldValue<byte[]>(index), bigEndian: true);
    private static string TextAt(SqliteDataReader row, int index) => Utf8.GetString(row.GetFieldValue<byte[]>(index));
    private static EncryptedDatabaseException InvalidStoredProfile() =>
        new("The stored profile could not be read. Recovery is required.");
}
