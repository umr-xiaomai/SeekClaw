using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using SeekClaw.Runtime.Data;
using SeekClaw.Runtime.Ssh;

namespace SeekClaw.Runtime.Projects;

public sealed class StoredProject
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Additional workspace folders beyond the primary <see cref="Path"/>.</summary>
    public List<string> WorkspaceFolders { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public IReadOnlyList<string> AllWorkspaceFolders()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { SeekClawDatabase.PathKey(Path) };
        var result = new List<string> { Path };
        foreach (var folder in WorkspaceFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string normalized;
            try
            {
                normalized = SeekClaw.Runtime.Ssh.SshPath.TryParse(folder, out _, out _)
                    ? folder
                    : System.IO.Path.GetFullPath(folder);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (keys.Add(SeekClawDatabase.PathKey(normalized))) result.Add(normalized);
        }
        return result;
    }
}

public interface IProjectStore
{
    IReadOnlyList<StoredProject> List();
    StoredProject? Get(string id);
    StoredProject Upsert(string? id, string path, string? name, IReadOnlyList<string>? workspaceFolders = null);
    void Remove(string id);
}

public sealed class ProjectStore(SeekClawDatabase database) : IProjectStore
{
    private const int MaximumWorkspaceFolders = 64;

    public IReadOnlyList<StoredProject> List()
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, name, workspace_folders, created_at, updated_at
            FROM projects
            ORDER BY updated_at DESC, name COLLATE NOCASE;
            """;
        using var reader = command.ExecuteReader();
        var projects = new List<StoredProject>();
        while (reader.Read()) projects.Add(ReadProject(reader));
        return projects;
    }

    public StoredProject? Get(string id)
    {
        ValidateId(id);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, path, name, workspace_folders, created_at, updated_at
            FROM projects WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadProject(reader) : null;
    }

    public StoredProject Upsert(string? id, string path, string? name, IReadOnlyList<string>? workspaceFolders = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Project path is required.", nameof(path));
        var fullPath = NormalizeFolder(path);
        string projectName;
        if (SshPath.TryParse(fullPath, out var connId, out var remotePath))
        {
            projectName = string.IsNullOrWhiteSpace(name)
                ? SshPath.GetDisplayName(remotePath, connId)
                : name.Trim();
        }
        else
        {
            projectName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : name.Trim();
            if (string.IsNullOrWhiteSpace(projectName)) projectName = fullPath;
        }
        var normalizedFolders = workspaceFolders is null ? null : NormalizeWorkspaceFolders(fullPath, workspaceFolders);

        // The SELECT-then-INSERT pattern can race with another process (CLI + daemon
        // run side by side) inserting the same path_key with a different id. Retry a
        // few times: the retried attempt finds the row and takes the update path.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return UpsertCore(id, fullPath, projectName, normalizedFolders);
            }
            catch (SqliteException ex) when (IsUniquePathKey(ex) && attempt < 2)
            {
                // Concurrent upsert of the same path; loop and let the next attempt
                // resolve the existing row.
            }
        }
    }

    private static string NormalizeFolder(string path)
    {
        if (SshPath.TryParse(path, out var connId, out var remotePath))
            return SshPath.Format(connId, remotePath);
        return Path.GetFullPath(path);
    }

    private static List<string> NormalizeWorkspaceFolders(string primary, IReadOnlyList<string> folders)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal) { SeekClawDatabase.PathKey(primary) };
        var result = new List<string>();
        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var normalized = NormalizeFolder(folder);
            if (keys.Add(SeekClawDatabase.PathKey(normalized))) result.Add(normalized);
            if (result.Count >= MaximumWorkspaceFolders) break;
        }
        return result;
    }

    private StoredProject UpsertCore(string? id, string fullPath, string projectName, List<string>? workspaceFolders)
    {
        var now = DateTimeOffset.UtcNow;

        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var existing = connection.CreateCommand())
        {
            existing.Transaction = transaction;
            existing.CommandText = "SELECT id, created_at, workspace_folders FROM projects WHERE path_key = $pathKey;";
            existing.Parameters.AddWithValue("$pathKey", SeekClawDatabase.PathKey(fullPath));
            using var reader = existing.ExecuteReader();
            if (reader.Read())
            {
                var existingId = reader.GetString(0);
                var createdAt = reader.GetString(1);
                var storedFolders = ParseWorkspaceFolders(reader.IsDBNull(2) ? null : reader.GetString(2));
                reader.Close();
                var resolvedFolders = workspaceFolders is null
                    ? NormalizeWorkspaceFolders(fullPath, storedFolders)
                    : NormalizeWorkspaceFolders(fullPath, workspaceFolders);
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE projects SET path = $path, name = $name, workspace_folders = $folders, updated_at = $updatedAt
                    WHERE id = $id;
                    """;
                update.Parameters.AddWithValue("$path", fullPath);
                update.Parameters.AddWithValue("$name", projectName);
                update.Parameters.AddWithValue("$folders", SerializeWorkspaceFolders(resolvedFolders));
                update.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
                update.Parameters.AddWithValue("$id", existingId);
                update.ExecuteNonQuery();
                transaction.Commit();
                return new StoredProject
                {
                    Id = existingId,
                    Path = fullPath,
                    Name = projectName,
                    WorkspaceFolders = resolvedFolders,
                    CreatedAt = DateTimeOffset.Parse(createdAt),
                    UpdatedAt = now,
                };
            }
        }

        var projectId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("D") : id.Trim();
        ValidateId(projectId);
        var insertedFolders = workspaceFolders is null
            ? []
            : NormalizeWorkspaceFolders(fullPath, workspaceFolders);
        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO projects(id, path, path_key, name, workspace_folders, created_at, updated_at)
                VALUES($id, $path, $pathKey, $name, $folders, $createdAt, $updatedAt)
                ON CONFLICT(id) DO UPDATE SET
                    path = excluded.path,
                    path_key = excluded.path_key,
                    name = excluded.name,
                    workspace_folders = CASE
                        WHEN $preserveFolders = 1 THEN projects.workspace_folders
                        ELSE excluded.workspace_folders
                    END,
                    updated_at = excluded.updated_at;
                """;
            insert.Parameters.AddWithValue("$id", projectId);
            insert.Parameters.AddWithValue("$path", fullPath);
            insert.Parameters.AddWithValue("$pathKey", SeekClawDatabase.PathKey(fullPath));
            insert.Parameters.AddWithValue("$name", projectName);
            insert.Parameters.AddWithValue("$folders", SerializeWorkspaceFolders(insertedFolders));
            insert.Parameters.AddWithValue("$preserveFolders", workspaceFolders is null ? 1 : 0);
            insert.Parameters.AddWithValue("$createdAt", now.ToString("O"));
            insert.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
            insert.ExecuteNonQuery();
        }
        var insertedCreatedAt = now;
        string? storedWorkspaceFolders = null;
        using (var readCreated = connection.CreateCommand())
        {
            readCreated.Transaction = transaction;
            readCreated.CommandText = "SELECT created_at, workspace_folders FROM projects WHERE id = $id;";
            readCreated.Parameters.AddWithValue("$id", projectId);
            using var reader = readCreated.ExecuteReader();
            if (reader.Read())
            {
                insertedCreatedAt = DateTimeOffset.Parse(reader.GetString(0));
                storedWorkspaceFolders = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }
        transaction.Commit();
        return new StoredProject
        {
            Id = projectId,
            Path = fullPath,
            Name = projectName,
            WorkspaceFolders = ParseWorkspaceFolders(storedWorkspaceFolders ?? SerializeWorkspaceFolders(insertedFolders)),
            CreatedAt = insertedCreatedAt,
            UpdatedAt = now,
        };
    }

    private static string SerializeWorkspaceFolders(IReadOnlyList<string> folders) =>
        new JsonArray(folders.Select(folder => (JsonNode)JsonValue.Create(folder)!).ToArray()).ToJsonString();

    private static List<string> ParseWorkspaceFolders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonNode.Parse(json) is JsonArray array
                ? array.OfType<JsonValue>()
                    .Select(value => value.TryGetValue<string>(out var folder) ? folder : null)
                    .Where(folder => !string.IsNullOrWhiteSpace(folder))
                    .Select(folder => folder!)
                    .ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool IsUniquePathKey(SqliteException ex) =>
        ex.SqliteErrorCode == 19 || ex.SqliteExtendedErrorCode is 2067 or 1555;

    public void Remove(string id)
    {
        ValidateId(id);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM projects WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() == 0)
            throw new KeyNotFoundException($"Project not found: {id}");
    }

    private static StoredProject ReadProject(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Path = reader.GetString(1),
        Name = reader.GetString(2),
        WorkspaceFolders = ParseWorkspaceFolders(reader.IsDBNull(3) ? null : reader.GetString(3)),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(4)),
        UpdatedAt = DateTimeOffset.Parse(reader.GetString(5)),
    };

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
            throw new ArgumentException("Invalid project id.", nameof(id));
    }
}
