using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IptvPlayer.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace IptvPlayer.Services;


public class VodResumeStore
{
    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IptvPlayer");

    private static readonly string DbPath = Path.Combine(CacheDirectory, "iptvplayer_cache.db");

    private readonly ILogger<VodResumeStore> _logger;

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public VodResumeStore(ILogger<VodResumeStore> logger)
    {
        _logger = logger;
        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            using var connection = new SqliteConnection($"Data Source={DbPath}");
            connection.Open();

            var walCmd = connection.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            walCmd.ExecuteNonQuery();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS vod_resume (
                    key TEXT PRIMARY KEY,
                    position_seconds REAL NOT NULL,
                    duration_seconds REAL NOT NULL,
                    episode_index INTEGER NOT NULL,
                    updated_at TEXT NOT NULL,
                    portal_playlist_id INTEGER
                );";
            cmd.ExecuteNonQuery();


            try
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE vod_resume ADD COLUMN portal_playlist_id INTEGER";
                alter.ExecuteNonQuery();
            }
            catch (SqliteException)
            {

            }

            // Online cinema season index (migration for existing DBs)
            try
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE vod_resume ADD COLUMN oc_season_index INTEGER NOT NULL DEFAULT -1";
                alter.ExecuteNonQuery();
            }
            catch (SqliteException)
            {

            }

            // Online cinema film page (migration for existing DBs)
            try
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = "ALTER TABLE vod_resume ADD COLUMN page_url TEXT";
                alter.ExecuteNonQuery();
            }
            catch (SqliteException)
            {

            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось инициализировать таблицу vod_resume.");
        }
    }


    // WAL + busy timeout: PlaylistDatabaseService maintains the same file —
    // writers queue instead of erroring, readers never block
    private async Task<SqliteConnection> OpenDbAsync()
    {
        var connection = new SqliteConnection($"Data Source={DbPath}");
        await connection.OpenAsync();
        var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync();
        return connection;
    }

    // Microsoft.Data.Sqlite runs the "async" calls synchronously on the
    // caller — this store is written every few seconds during VOD playback,
    // so the work happens on the pool, never on the UI thread
    public Task<Dictionary<string, VodResumePosition>> LoadAllAsync() => Task.Run(LoadAllCoreAsync);

    private async Task<Dictionary<string, VodResumePosition>> LoadAllCoreAsync()
    {
        var result = new Dictionary<string, VodResumePosition>();
        try
        {
            using var connection = await OpenDbAsync();

            var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                SELECT key, position_seconds, duration_seconds, episode_index, updated_at, portal_playlist_id, oc_season_index, page_url
                FROM vod_resume";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var position = new VodResumePosition
                {
                    PositionSeconds = reader.GetDouble(1),
                    DurationSeconds = reader.GetDouble(2),
                    EpisodeIndex = reader.GetInt32(3),
                    UpdatedAt = DateTime.TryParse(reader.GetString(4), out var at) ? at : DateTime.Now,
                    PortalPlaylistId = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    OcSeasonIndex = reader.FieldCount > 6 && !reader.IsDBNull(6) ? reader.GetInt32(6) : -1,
                    PageUrl = reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetString(7) : null
                };
                result[reader.GetString(0)] = position;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось загрузить позиции просмотра из SQLite.");
        }

        return result;
    }


    public Task SaveAllAsync(IReadOnlyDictionary<string, VodResumePosition> positions) =>
        Task.Run(() => SaveAllCoreAsync(positions));

    private async Task SaveAllCoreAsync(IReadOnlyDictionary<string, VodResumePosition> positions)
    {
        // Defensive snapshot before first await: caller may mutate the live dictionary
        var snapshot = new Dictionary<string, VodResumePosition>(positions);

        if (snapshot.Count == 0)
        {
            // Empty in-memory state is transient (list not loaded yet) — never wipe stored positions
            return;
        }

        await _saveGate.WaitAsync();
        try
        {
            using var connection = await OpenDbAsync();

            using var transaction = await connection.BeginTransactionAsync();
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = (SqliteTransaction)transaction;
                cmd.CommandText = @"
                    INSERT INTO vod_resume (key, position_seconds, duration_seconds, episode_index, updated_at, portal_playlist_id, oc_season_index, page_url)
                    VALUES ($key, $pos, $dur, $ep, $at, $pid, $season, $url)
                    ON CONFLICT(key) DO UPDATE SET
                        position_seconds = $pos, duration_seconds = $dur,
                        episode_index = $ep, updated_at = $at, portal_playlist_id = $pid, oc_season_index = $season,
                        page_url = $url";
                var key = cmd.Parameters.Add("$key", SqliteType.Text);
                var pos = cmd.Parameters.Add("$pos", SqliteType.Real);
                var dur = cmd.Parameters.Add("$dur", SqliteType.Real);
                var ep = cmd.Parameters.Add("$ep", SqliteType.Integer);
                var at = cmd.Parameters.Add("$at", SqliteType.Text);
                var pid = cmd.Parameters.Add("$pid", SqliteType.Integer);
                var season = cmd.Parameters.Add("$season", SqliteType.Integer);
                var url = cmd.Parameters.Add("$url", SqliteType.Text);

                foreach (var (k, p) in snapshot)
                {
                    key.Value = k;
                    pos.Value = p.PositionSeconds;
                    dur.Value = p.DurationSeconds;
                    ep.Value = p.EpisodeIndex;
                    at.Value = p.UpdatedAt.ToString("O");
                    pid.Value = (object?)p.PortalPlaylistId ?? DBNull.Value;
                    season.Value = p.OcSeasonIndex;
                    url.Value = (object?)p.PageUrl ?? DBNull.Value;
                    await cmd.ExecuteNonQueryAsync();
                }
            }


            var keys = snapshot.Keys.ToArray();
            var delete = connection.CreateCommand();
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = $@"
                DELETE FROM vod_resume
                WHERE key NOT IN ({string.Join(",", keys.Select((_, i) => $"$k{i}"))})";
            for (var i = 0; i < keys.Length; i++)
            {
                delete.Parameters.Add($"$k{i}", SqliteType.Text).Value = keys[i];
            }

            await delete.ExecuteNonQueryAsync();

            await transaction.CommitAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Не удалось сохранить позиции просмотра в SQLite.");
        }
        finally
        {
            _saveGate.Release();
        }
    }
}
