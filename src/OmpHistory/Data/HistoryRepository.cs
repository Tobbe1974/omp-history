using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OmpHistory.Models;

namespace OmpHistory.Data;

public sealed class HistoryRepository
{
    private readonly string _connectionString;
    private readonly OmpHistory.Services.HistoryNotifier _notifier;
    private readonly object _settingsLock = new();
    private AppSettingsRecord? _cachedSettings;
    public HistoryRepository(string dbPath, OmpHistory.Services.HistoryNotifier notifier)
    {
        var fullPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            ForeignKeys = true
        }.ToString();

        _notifier = notifier;
        InitializeDatabase();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeDatabase()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions (
                session_id TEXT PRIMARY KEY,
                repo TEXT NOT NULL,
                name TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                repo_path TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_sessions_repo ON sessions(repo);

            CREATE TABLE IF NOT EXISTS conversations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                prompt TEXT NOT NULL,
                response_md TEXT NOT NULL,
                created_at TEXT NOT NULL,
                diff_patch TEXT,
                git_tree_before TEXT,
                git_tree_after TEXT,
                thoughts_md TEXT,
                is_pending INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (session_id) REFERENCES sessions(session_id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_conversations_session_id ON conversations(session_id);

            CREATE TABLE IF NOT EXISTS deleted_sessions (
                session_id TEXT PRIMARY KEY,
                deleted_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS suggestions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                repo TEXT NOT NULL,
                repo_path TEXT,
                session_id TEXT,
                conversation_id INTEGER,
                title TEXT NOT NULL,
                human_summary TEXT NOT NULL,
                agent_context TEXT NOT NULL,
                file_paths TEXT,
                severity TEXT,
                status TEXT NOT NULL DEFAULT 'open',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_suggestions_repo ON suggestions(repo);
            CREATE INDEX IF NOT EXISTS idx_suggestions_conversation_id ON suggestions(conversation_id);

            CREATE TABLE IF NOT EXISTS personal_docs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE,
                content TEXT NOT NULL,
                is_enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS personal_doc_resolutions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                doc_id INTEGER NOT NULL,
                repo TEXT NOT NULL DEFAULT '',
                personal_statement TEXT NOT NULL,
                agents_statement TEXT NOT NULL DEFAULT '',
                winner TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                FOREIGN KEY (doc_id) REFERENCES personal_docs(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_personal_doc_resolutions_doc_id ON personal_doc_resolutions(doc_id);
            """;
        cmd.ExecuteNonQuery();
        SeedBaselinePersonalDoc(conn);

        try
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE sessions ADD COLUMN repo_path TEXT;";
            alterCmd.ExecuteNonQuery();
        }
        catch
        {
            // Column already exists
        }

        foreach (var alterSql in new[]
        {
            "ALTER TABLE conversations ADD COLUMN diff_patch TEXT;",
            "ALTER TABLE conversations ADD COLUMN git_tree_before TEXT;",
            "ALTER TABLE conversations ADD COLUMN git_tree_after TEXT;",
            "ALTER TABLE conversations ADD COLUMN credits_used REAL;",
            "ALTER TABLE conversations ADD COLUMN cost_usd REAL;",
            "ALTER TABLE conversations ADD COLUMN total_tokens INTEGER;",
            "ALTER TABLE conversations ADD COLUMN model TEXT;",
            "ALTER TABLE conversations ADD COLUMN thoughts_md TEXT;",
            "ALTER TABLE conversations ADD COLUMN is_pending INTEGER NOT NULL DEFAULT 0;"
        })
        {
            try
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = alterSql;
                alterCmd.ExecuteNonQuery();
            }
            catch
            {
                // Column already exists
            }
        }
    }

    public void UpsertSession(string sessionId, string repo, string name, string? repoPath = null)
    {
        var now = DateTime.UtcNow.ToString("O");
        var normalizedRepo = string.IsNullOrWhiteSpace(repo) ? "unknown" : repo.Trim();
        var normalizedName = string.IsNullOrWhiteSpace(name) ? sessionId[..Math.Min(8, sessionId.Length)] : name.Trim();
        var normalizedRepoPath = string.IsNullOrWhiteSpace(repoPath) ? null : repoPath.Trim();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions (session_id, repo, name, created_at, updated_at, repo_path)
            VALUES ($sessionId, $repo, $name, $now, $now, $repoPath)
            ON CONFLICT(session_id) DO UPDATE SET
                repo = CASE WHEN excluded.repo <> 'unknown' THEN excluded.repo ELSE sessions.repo END,
                name = excluded.name,
                updated_at = excluded.updated_at,
                repo_path = COALESCE(excluded.repo_path, sessions.repo_path);
            DELETE FROM deleted_sessions WHERE session_id = $sessionId;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId);
        cmd.Parameters.AddWithValue("$repo", normalizedRepo);
        cmd.Parameters.AddWithValue("$name", normalizedName);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$repoPath", (object?)normalizedRepoPath ?? DBNull.Value);
        cmd.ExecuteNonQuery();

        _notifier.NotifyChanged();
    }

    public void UpdateSessionRepoPath(string sessionId, string? repoPath)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(repoPath))
        {
            return;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sessions
            SET repo_path = $repoPath
            WHERE session_id = $sessionId AND (repo_path IS NULL OR repo_path <> $repoPath);
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId.Trim());
        cmd.Parameters.AddWithValue("$repoPath", repoPath.Trim());
        cmd.ExecuteNonQuery();
    }

    public bool RenameSession(string sessionId, string name, string? repo = null, string? repoPath = null)
    {
        var now = DateTime.UtcNow.ToString("O");
        var normalizedName = name.Trim();
        var normalizedRepoPath = string.IsNullOrWhiteSpace(repoPath) ? null : repoPath.Trim();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE sessions
            SET name = $name,
                updated_at = $now,
                repo_path = COALESCE($repoPath, repo_path)
            WHERE session_id = $sessionId;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId);
        cmd.Parameters.AddWithValue("$name", normalizedName);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$repoPath", (object?)normalizedRepoPath ?? DBNull.Value);

        var rows = cmd.ExecuteNonQuery();
        if (rows == 0 && !string.IsNullOrWhiteSpace(repo))
        {
            UpsertSession(sessionId, repo, normalizedName, normalizedRepoPath);
            return true;
        }

        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }

        return false;
    }

    public bool DeleteSession(string sessionId)
    {
        var now = DateTime.UtcNow.ToString("O");
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM sessions WHERE session_id = $sessionId;";
        cmd.Parameters.AddWithValue("$sessionId", sessionId);
        var rows = cmd.ExecuteNonQuery();

        using var tombCmd = conn.CreateCommand();
        tombCmd.CommandText = """
            INSERT INTO deleted_sessions (session_id, deleted_at)
            VALUES ($sessionId, $now)
            ON CONFLICT(session_id) DO UPDATE SET deleted_at = excluded.deleted_at;
            """;
        tombCmd.Parameters.AddWithValue("$sessionId", sessionId);
        tombCmd.Parameters.AddWithValue("$now", now);
        tombCmd.ExecuteNonQuery();

        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }
        return false;
    }

    public IReadOnlyList<string> GetDeletedSessionIds()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id
            FROM deleted_sessions
            ORDER BY deleted_at DESC
            LIMIT 500;
            """;

        var list = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
        }
        return list;
    }

    public ConversationRecord AddConversation(
        string sessionId,
        string prompt,
        string responseMd,
        string? repo = null,
        string? sessionName = null,
        string? repoPath = null,
        string? diffPatch = null,
        string? gitTreeBefore = null,
        string? gitTreeAfter = null,
        double? creditsUsed = null,
        double? costUsd = null,
        long? totalTokens = null,
        string? model = null,
        IReadOnlyList<long>? suggestionIds = null,
        string? thoughtsMd = null,
        bool isPending = false,
        long? existingConversationId = null)
    {
        if (existingConversationId is > 0)
        {
            var updated = UpdateConversation(
                existingConversationId.Value,
                new UpdateConversationRequest(
                    ResponseMd: responseMd,
                    ThoughtsMd: thoughtsMd,
                    IsPending: isPending,
                    DiffPatch: diffPatch,
                    GitTreeBefore: gitTreeBefore,
                    GitTreeAfter: gitTreeAfter,
                    CreditsUsed: creditsUsed,
                    CostUsd: costUsd,
                    TotalTokens: totalTokens,
                    Model: model,
                    SuggestionIds: suggestionIds,
                    Repo: repo,
                    SessionName: sessionName,
                    RepoPath: repoPath));
            if (updated is not null)
            {
                return updated;
            }
        }

        var now = DateTime.UtcNow.ToString("O");
        var normalizedRepoPath = string.IsNullOrWhiteSpace(repoPath) ? null : repoPath.Trim();
        var normalizedDiffPatch = string.IsNullOrWhiteSpace(diffPatch) ? null : diffPatch;
        var normalizedTreeBefore = string.IsNullOrWhiteSpace(gitTreeBefore) ? null : gitTreeBefore.Trim();
        var normalizedTreeAfter = string.IsNullOrWhiteSpace(gitTreeAfter) ? null : gitTreeAfter.Trim();
        var normalizedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var normalizedThoughts = string.IsNullOrWhiteSpace(thoughtsMd) ? null : thoughtsMd.Trim();
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        var fallbackRepo = string.IsNullOrWhiteSpace(repo) ? "unknown" : repo.Trim();
        using (var ensureCmd = conn.CreateCommand())
        {
            ensureCmd.Transaction = tx;
            var fallbackName = !string.IsNullOrWhiteSpace(sessionName)
                ? sessionName.Trim()
                : FirstLinePreview(prompt, 60);

            ensureCmd.CommandText = """
                INSERT INTO sessions (session_id, repo, name, created_at, updated_at, repo_path)
                VALUES ($sessionId, $repo, $name, $now, $now, $repoPath)
                ON CONFLICT(session_id) DO UPDATE SET
                    updated_at = $now,
                    repo = CASE WHEN sessions.repo = 'unknown' AND $repo <> 'unknown' THEN $repo ELSE sessions.repo END,
                    name = CASE WHEN $hasExplicitName = 1 THEN $name ELSE sessions.name END,
                    repo_path = COALESCE(excluded.repo_path, sessions.repo_path);
                """;
            ensureCmd.Parameters.AddWithValue("$sessionId", sessionId);
            ensureCmd.Parameters.AddWithValue("$repo", fallbackRepo);
            ensureCmd.Parameters.AddWithValue("$name", fallbackName);
            ensureCmd.Parameters.AddWithValue("$hasExplicitName", !string.IsNullOrWhiteSpace(sessionName) ? 1 : 0);
            ensureCmd.Parameters.AddWithValue("$now", now);
            ensureCmd.Parameters.AddWithValue("$repoPath", (object?)normalizedRepoPath ?? DBNull.Value);
            ensureCmd.ExecuteNonQuery();
        }

        string effectiveRepo = fallbackRepo;
        using (var repoCmd = conn.CreateCommand())
        {
            repoCmd.Transaction = tx;
            repoCmd.CommandText = "SELECT repo FROM sessions WHERE session_id = $sessionId;";
            repoCmd.Parameters.AddWithValue("$sessionId", sessionId);
            if (repoCmd.ExecuteScalar() is string dbRepo && !string.IsNullOrWhiteSpace(dbRepo))
            {
                effectiveRepo = dbRepo;
            }
        }

        long id;
        using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO conversations (session_id, prompt, response_md, created_at, diff_patch, git_tree_before, git_tree_after, credits_used, cost_usd, total_tokens, model, thoughts_md, is_pending)
                VALUES ($sessionId, $prompt, $responseMd, $now, $diffPatch, $gitTreeBefore, $gitTreeAfter, $creditsUsed, $costUsd, $totalTokens, $model, $thoughtsMd, $isPending);
                SELECT last_insert_rowid();
                """;
            insertCmd.Parameters.AddWithValue("$sessionId", sessionId);
            insertCmd.Parameters.AddWithValue("$prompt", prompt);
            insertCmd.Parameters.AddWithValue("$responseMd", responseMd);
            insertCmd.Parameters.AddWithValue("$now", now);
            insertCmd.Parameters.AddWithValue("$diffPatch", (object?)normalizedDiffPatch ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$gitTreeBefore", (object?)normalizedTreeBefore ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$gitTreeAfter", (object?)normalizedTreeAfter ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$creditsUsed", (object?)creditsUsed ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$costUsd", (object?)costUsd ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$totalTokens", (object?)totalTokens ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$model", (object?)normalizedModel ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$thoughtsMd", (object?)normalizedThoughts ?? DBNull.Value);
            insertCmd.Parameters.AddWithValue("$isPending", isPending ? 1 : 0);
            id = (long)insertCmd.ExecuteScalar()!;
        }
        var linkedSuggestions = 0;
        if (suggestionIds is { Count: > 0 })
        {
            foreach (var sugId in suggestionIds.Distinct())
            {
                if (sugId <= 0) continue;
                using var linkCmd = conn.CreateCommand();
                linkCmd.Transaction = tx;
                linkCmd.CommandText = """
                    UPDATE suggestions
                    SET conversation_id = $convId,
                        session_id = COALESCE(session_id, $sessionId),
                        updated_at = $now
                    WHERE id = $sugId;
                    """;
                linkCmd.Parameters.AddWithValue("$convId", id);
                linkCmd.Parameters.AddWithValue("$sessionId", sessionId);
                linkCmd.Parameters.AddWithValue("$now", now);
                linkCmd.Parameters.AddWithValue("$sugId", sugId);
                linkedSuggestions += linkCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
        _notifier.NotifyConversationAdded(effectiveRepo, sessionId, id);

        return new ConversationRecord(
            id,
            sessionId,
            prompt,
            responseMd,
            now,
            normalizedDiffPatch,
            normalizedTreeBefore,
            normalizedTreeAfter,
            creditsUsed,
            costUsd,
            totalTokens,
            normalizedModel,
            linkedSuggestions,
            normalizedThoughts,
            isPending);
    }

    public ConversationRecord? UpdateConversation(long conversationId, UpdateConversationRequest req)
    {
        var now = DateTime.UtcNow.ToString("O");
        using var conn = OpenConnection();
        using var tx = conn.BeginTransaction();

        ConversationRecord? existing = null;
        using (var getCmd = conn.CreateCommand())
        {
            getCmd.Transaction = tx;
            getCmd.CommandText = """
                SELECT c.id,
                       c.session_id,
                       c.prompt,
                       c.response_md,
                       c.created_at,
                       c.diff_patch,
                       c.git_tree_before,
                       c.git_tree_after,
                       c.credits_used,
                       c.cost_usd,
                       c.total_tokens,
                       c.model,
                       (SELECT COUNT(*) FROM suggestions sg WHERE sg.conversation_id = c.id) AS suggestion_count,
                       c.thoughts_md,
                       c.is_pending
                FROM conversations c
                WHERE c.id = $id
                LIMIT 1;
                """;
            getCmd.Parameters.AddWithValue("$id", conversationId);
            using var reader = getCmd.ExecuteReader();
            if (reader.Read())
            {
                existing = ReadConversationRecord(reader);
            }
        }

        if (existing is null)
        {
            return null;
        }

        var newResponseMd = req.ResponseMd ?? existing.ResponseMd;
        var newThoughtsMd = req.ThoughtsMd is not null
            ? (string.IsNullOrWhiteSpace(req.ThoughtsMd) ? null : req.ThoughtsMd.Trim())
            : existing.ThoughtsMd;
        var newIsPending = req.IsPending ?? existing.IsPending;
        var newDiffPatch = req.DiffPatch is not null
            ? (string.IsNullOrWhiteSpace(req.DiffPatch) ? null : req.DiffPatch)
            : existing.DiffPatch;
        var newTreeBefore = !string.IsNullOrWhiteSpace(req.GitTreeBefore)
            ? req.GitTreeBefore.Trim()
            : existing.GitTreeBefore;
        var newTreeAfter = !string.IsNullOrWhiteSpace(req.GitTreeAfter)
            ? req.GitTreeAfter.Trim()
            : existing.GitTreeAfter;
        var newCreditsUsed = req.CreditsUsed ?? existing.CreditsUsed;
        var newCostUsd = req.CostUsd ?? existing.CostUsd;
        var newTotalTokens = req.TotalTokens ?? existing.TotalTokens;
        var newModel = !string.IsNullOrWhiteSpace(req.Model) ? req.Model.Trim() : existing.Model;

        using (var updCmd = conn.CreateCommand())
        {
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE conversations
                SET response_md = $responseMd,
                    thoughts_md = $thoughtsMd,
                    is_pending = $isPending,
                    diff_patch = $diffPatch,
                    git_tree_before = $gitTreeBefore,
                    git_tree_after = $gitTreeAfter,
                    credits_used = $creditsUsed,
                    cost_usd = $costUsd,
                    total_tokens = $totalTokens,
                    model = $model
                WHERE id = $id;
                """;
            updCmd.Parameters.AddWithValue("$id", conversationId);
            updCmd.Parameters.AddWithValue("$responseMd", newResponseMd);
            updCmd.Parameters.AddWithValue("$thoughtsMd", (object?)newThoughtsMd ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$isPending", newIsPending ? 1 : 0);
            updCmd.Parameters.AddWithValue("$diffPatch", (object?)newDiffPatch ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$gitTreeBefore", (object?)newTreeBefore ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$gitTreeAfter", (object?)newTreeAfter ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$creditsUsed", (object?)newCreditsUsed ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$costUsd", (object?)newCostUsd ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$totalTokens", (object?)newTotalTokens ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$model", (object?)newModel ?? DBNull.Value);
            updCmd.ExecuteNonQuery();
        }

        using (var sessUpdCmd = conn.CreateCommand())
        {
            sessUpdCmd.Transaction = tx;
            var normalizedRepoPath = string.IsNullOrWhiteSpace(req.RepoPath) ? null : req.RepoPath.Trim();
            sessUpdCmd.CommandText = """
                UPDATE sessions
                SET updated_at = $now,
                    name = CASE WHEN $hasExplicitName = 1 THEN $name ELSE name END,
                    repo_path = COALESCE($repoPath, repo_path)
                WHERE session_id = $sessionId;
                """;
            sessUpdCmd.Parameters.AddWithValue("$now", now);
            sessUpdCmd.Parameters.AddWithValue("$hasExplicitName", !string.IsNullOrWhiteSpace(req.SessionName) ? 1 : 0);
            sessUpdCmd.Parameters.AddWithValue("$name", req.SessionName?.Trim() ?? string.Empty);
            sessUpdCmd.Parameters.AddWithValue("$repoPath", (object?)normalizedRepoPath ?? DBNull.Value);
            sessUpdCmd.Parameters.AddWithValue("$sessionId", existing.SessionId);
            sessUpdCmd.ExecuteNonQuery();
        }

        if (req.SuggestionIds is { Count: > 0 })
        {
            foreach (var sugId in req.SuggestionIds.Distinct())
            {
                if (sugId <= 0) continue;
                using var linkCmd = conn.CreateCommand();
                linkCmd.Transaction = tx;
                linkCmd.CommandText = """
                    UPDATE suggestions
                    SET conversation_id = $convId,
                        session_id = COALESCE(session_id, $sessionId),
                        updated_at = $now
                    WHERE id = $sugId;
                    """;
                linkCmd.Parameters.AddWithValue("$convId", conversationId);
                linkCmd.Parameters.AddWithValue("$sessionId", existing.SessionId);
                linkCmd.Parameters.AddWithValue("$now", now);
                linkCmd.Parameters.AddWithValue("$sugId", sugId);
                linkCmd.ExecuteNonQuery();
            }
        }

        int finalSuggestionCount;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*) FROM suggestions WHERE conversation_id = $convId;";
            countCmd.Parameters.AddWithValue("$convId", conversationId);
            finalSuggestionCount = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0);
        }

        tx.Commit();
        _notifier.NotifyChanged();

        return new ConversationRecord(
            existing.Id,
            existing.SessionId,
            existing.Prompt,
            newResponseMd,
            existing.CreatedAt,
            newDiffPatch,
            newTreeBefore,
            newTreeAfter,
            newCreditsUsed,
            newCostUsd,
            newTotalTokens,
            newModel,
            finalSuggestionCount,
            newThoughtsMd,
            newIsPending);
    }

    public bool DeleteConversation(long conversationId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM conversations WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", conversationId);
        var rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }
        return false;
    }
    public IReadOnlyList<RepoSummary> GetRepos()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT repo,
                   COUNT(*) AS session_count,
                   MAX(updated_at) AS last_updated,
                   MAX(repo_path) AS repo_path
            FROM sessions
            GROUP BY repo
            ORDER BY last_updated DESC, repo ASC;
            """;

        var list = new List<RepoSummary>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new RepoSummary(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return list;
    }

    public string? GetRepoPath(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT repo_path
            FROM sessions
            WHERE repo = $repo AND repo_path IS NOT NULL AND TRIM(repo_path) <> ''
            ORDER BY updated_at DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$repo", repo.Trim());
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyList<SessionRecord> GetSessionsByRepo(string repo)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.session_id,
                   s.repo,
                   s.name,
                   s.created_at,
                   s.updated_at,
                   COUNT(c.id) AS conversation_count,
                   SUM(c.credits_used) AS total_credits,
                   SUM(c.cost_usd) AS total_cost_usd,
                   SUM(c.total_tokens) AS total_tokens
            FROM sessions s
            LEFT JOIN conversations c ON c.session_id = s.session_id
            WHERE s.repo = $repo
            GROUP BY s.session_id, s.repo, s.name, s.created_at, s.updated_at
            ORDER BY s.updated_at DESC, s.created_at DESC;
            """;
        cmd.Parameters.AddWithValue("$repo", repo);

        var list = new List<SessionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadSessionRecord(reader));
        }
        return list;
    }

    public IReadOnlyList<SessionRecord> GetAllSessions(int limit = 100)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.session_id,
                   s.repo,
                   s.name,
                   s.created_at,
                   s.updated_at,
                   COUNT(c.id) AS conversation_count,
                   SUM(c.credits_used) AS total_credits,
                   SUM(c.cost_usd) AS total_cost_usd,
                   SUM(c.total_tokens) AS total_tokens
            FROM sessions s
            LEFT JOIN conversations c ON c.session_id = s.session_id
            GROUP BY s.session_id, s.repo, s.name, s.created_at, s.updated_at
            ORDER BY s.updated_at DESC, s.created_at DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<SessionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadSessionRecord(reader));
        }
        return list;
    }

    public SessionRecord? GetSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.session_id,
                   s.repo,
                   s.name,
                   s.created_at,
                   s.updated_at,
                   COUNT(c.id) AS conversation_count,
                   SUM(c.credits_used) AS total_credits,
                   SUM(c.cost_usd) AS total_cost_usd,
                   SUM(c.total_tokens) AS total_tokens
            FROM sessions s
            LEFT JOIN conversations c ON c.session_id = s.session_id
            WHERE s.session_id = $sessionId
            GROUP BY s.session_id, s.repo, s.name, s.created_at, s.updated_at
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId.Trim());

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            return ReadSessionRecord(reader);
        }
        return null;
    }

    private static SessionRecord ReadSessionRecord(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetDouble(6),
            reader.IsDBNull(7) ? null : reader.GetDouble(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8));

    public string? ExportSessionJsonl(string sessionId, string? targetCwd = null, string? model = null)
    {
        var session = GetSession(sessionId);
        if (session is null)
        {
            return null;
        }

        var conversations = GetConversations(session.SessionId);
        var resolvedCwd = !string.IsNullOrWhiteSpace(targetCwd)
            ? targetCwd.Trim()
            : (GetRepoPath(session.Repo) ?? "/work");
        var normalizedModel = !string.IsNullOrWhiteSpace(model) ? model.Trim() : null;
        string? providerPart = null;
        string? modelIdPart = null;
        if (!string.IsNullOrWhiteSpace(normalizedModel))
        {
            var slashIdx = normalizedModel.IndexOf('/');
            if (slashIdx > 0 && slashIdx < normalizedModel.Length - 1)
            {
                providerPart = normalizedModel[..slashIdx];
                modelIdPart = normalizedModel[(slashIdx + 1)..];
            }
            else
            {
                modelIdPart = normalizedModel;
            }
        }

        var sb = new StringBuilder();

        var sessionHeader = new
        {
            type = "session",
            version = 3,
            id = session.SessionId,
            timestamp = session.CreatedAt,
            cwd = resolvedCwd,
            title = session.Name,
            titleSource = "user"
        };
        sb.AppendLine(JsonSerializer.Serialize(sessionHeader));

        string? parentId = null;
        if (!string.IsNullOrWhiteSpace(normalizedModel))
        {
            var modelChangeId = "m0000001";
            var modelChangeEntry = new
            {
                type = "model_change",
                id = modelChangeId,
                parentId,
                timestamp = session.CreatedAt,
                model = normalizedModel,
                role = "default",
                resolvedModelIsFallback = false
            };
            sb.AppendLine(JsonSerializer.Serialize(modelChangeEntry));
            parentId = modelChangeId;
        }

        for (var i = 0; i < conversations.Count; i++)
        {
            var conv = conversations[i];
            var turnNum = i + 1;
            var userEntryId = $"u{turnNum:x7}";
            var asstEntryId = $"a{turnNum:x7}";
            var tsMs = DateTimeOffset.TryParse(conv.CreatedAt, out var dto)
                ? dto.ToUnixTimeMilliseconds()
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var userEntry = new
            {
                type = "message",
                id = userEntryId,
                parentId,
                timestamp = conv.CreatedAt,
                message = new
                {
                    role = "user",
                    content = new[]
                    {
                        new { type = "text", text = conv.Prompt ?? string.Empty }
                    },
                    attribution = "user",
                    timestamp = tsMs
                }
            };
            sb.AppendLine(JsonSerializer.Serialize(userEntry));

            object asstMessage = (!string.IsNullOrWhiteSpace(providerPart) && !string.IsNullOrWhiteSpace(modelIdPart))
                ? new
                {
                    role = "assistant",
                    provider = providerPart,
                    model = modelIdPart,
                    content = new[]
                    {
                        new { type = "text", text = conv.ResponseMd ?? string.Empty }
                    },
                    stopReason = "stop",
                    timestamp = tsMs + 1
                }
                : new
                {
                    role = "assistant",
                    content = new[]
                    {
                        new { type = "text", text = conv.ResponseMd ?? string.Empty }
                    },
                    stopReason = "stop",
                    timestamp = tsMs + 1
                };

            var asstEntry = new
            {
                type = "message",
                id = asstEntryId,
                parentId = userEntryId,
                timestamp = conv.CreatedAt,
                message = asstMessage
            };
            sb.AppendLine(JsonSerializer.Serialize(asstEntry));
            parentId = asstEntryId;
        }

        return sb.ToString();
    }

    public IReadOnlyList<ConversationRecord> GetConversations(string sessionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.id,
                   c.session_id,
                   c.prompt,
                   c.response_md,
                   c.created_at,
                   c.diff_patch,
                   c.git_tree_before,
                   c.git_tree_after,
                   c.credits_used,
                   c.cost_usd,
                   c.total_tokens,
                   c.model,
                   (SELECT COUNT(*) FROM suggestions sg WHERE sg.conversation_id = c.id) AS suggestion_count,
                   c.thoughts_md,
                   c.is_pending
            FROM conversations c
            WHERE c.session_id = $sessionId
            ORDER BY c.id ASC;
            """;
        cmd.Parameters.AddWithValue("$sessionId", sessionId);

        var list = new List<ConversationRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadConversationRecord(reader));
        }
        return list;
    }

    private static ConversationRecord ReadConversationRecord(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetDouble(8),
            reader.IsDBNull(9) ? null : reader.GetDouble(9),
            reader.IsDBNull(10) ? null : reader.GetInt64(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.GetInt32(12),
            reader.FieldCount > 13 && !reader.IsDBNull(13) ? reader.GetString(13) : null,
            reader.FieldCount > 14 && !reader.IsDBNull(14) && reader.GetInt64(14) != 0);

    public TurnDetailsRecord? GetTurnDetails(long conversationId)
    {
        ConversationRecord? target = null;
        string? sessionId = null;

        using (var conn = OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT c.id,
                       c.session_id,
                       c.prompt,
                       c.response_md,
                       c.created_at,
                       c.diff_patch,
                       c.git_tree_before,
                       c.git_tree_after,
                       c.credits_used,
                       c.cost_usd,
                       c.total_tokens,
                       c.model,
                       (SELECT COUNT(*) FROM suggestions sg WHERE sg.conversation_id = c.id) AS suggestion_count,
                       c.thoughts_md,
                       c.is_pending
                FROM conversations c
                WHERE c.id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", conversationId);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                target = ReadConversationRecord(reader);
                sessionId = target.SessionId;
            }
        }
        if (target is null || string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var session = GetSession(sessionId);
        if (session is null)
        {
            return null;
        }

        var allInSession = GetConversations(sessionId);
        var turnNumber = 1;
        for (var i = 0; i < allInSession.Count; i++)
        {
            if (allInSession[i].Id == conversationId)
            {
                turnNumber = i + 1;
                break;
            }
        }

        return new TurnDetailsRecord(target, session, turnNumber, Math.Max(allInSession.Count, turnNumber));
    }

    public AppSettingsRecord GetAppSettings()
    {
        var cached = _cachedSettings;
        if (cached is not null)
        {
            return cached;
        }

        lock (_settingsLock)
        {
            if (_cachedSettings is not null)
            {
                return _cachedSettings;
            }

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var conn = OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT key, value FROM app_settings;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    dict[reader.GetString(0)] = reader.GetString(1);
                }
            }

            var autoSelect = !dict.TryGetValue("auto_select_new_conversation", out var autoStr)
                || !bool.TryParse(autoStr, out var parsedAuto)
                || parsedAuto;
            var pinLists = !dict.TryGetValue("pin_lists", out var pinStr)
                || !bool.TryParse(pinStr, out var parsedPin)
                || parsedPin;
            var ntfyEnabled = dict.TryGetValue("ntfy_enabled", out var ntfyEnStr)
                && bool.TryParse(ntfyEnStr, out var parsedNtfy)
                && parsedNtfy;
            var ntfyServerUrl = dict.TryGetValue("ntfy_server_url", out var srv) && !string.IsNullOrWhiteSpace(srv)
                ? srv.Trim().TrimEnd('/')
                : "https://skegriebyavag13.duckdns.org";
            var ntfyTopic = dict.TryGetValue("ntfy_topic", out var top) && !string.IsNullOrWhiteSpace(top)
                ? top.Trim().Trim('/')
                : "omp-history";
            var askBeforeDeleteSession = !dict.TryGetValue("ask_before_delete_session", out var askSessStr)
                || !bool.TryParse(askSessStr, out var parsedAskSess)
                || parsedAskSess;
            var askBeforeDeleteSuggestion = !dict.TryGetValue("ask_before_delete_suggestion", out var askSugStr)
                || !bool.TryParse(askSugStr, out var parsedAskSug)
                || parsedAskSug;

            _cachedSettings = new AppSettingsRecord(
                AutoSelectNewConversation: autoSelect,
                PinLists: pinLists,
                NtfyEnabled: ntfyEnabled,
                NtfyServerUrl: ntfyServerUrl,
                NtfyTopic: ntfyTopic,
                AskBeforeDeleteSession: askBeforeDeleteSession,
                AskBeforeDeleteSuggestion: askBeforeDeleteSuggestion);
            return _cachedSettings;
        }
    }

    public AppSettingsRecord SaveAppSettings(AppSettingsRecord settings)
    {
        var normalizedServer = string.IsNullOrWhiteSpace(settings.NtfyServerUrl)
            ? "https://skegriebyavag13.duckdns.org"
            : settings.NtfyServerUrl.Trim().TrimEnd('/');
        var normalizedTopic = string.IsNullOrWhiteSpace(settings.NtfyTopic)
            ? "omp-history"
            : settings.NtfyTopic.Trim().Trim('/');

        var normalized = new AppSettingsRecord(
            AutoSelectNewConversation: settings.AutoSelectNewConversation,
            PinLists: settings.PinLists,
            NtfyEnabled: settings.NtfyEnabled,
            NtfyServerUrl: normalizedServer,
            NtfyTopic: normalizedTopic,
            AskBeforeDeleteSession: settings.AskBeforeDeleteSession,
            AskBeforeDeleteSuggestion: settings.AskBeforeDeleteSuggestion);

        var pairs = new (string Key, string Value)[]
        {
            ("auto_select_new_conversation", normalized.AutoSelectNewConversation ? "true" : "false"),
            ("pin_lists", normalized.PinLists ? "true" : "false"),
            ("ntfy_enabled", normalized.NtfyEnabled ? "true" : "false"),
            ("ntfy_server_url", normalized.NtfyServerUrl),
            ("ntfy_topic", normalized.NtfyTopic),
            ("ask_before_delete_session", normalized.AskBeforeDeleteSession ? "true" : "false"),
            ("ask_before_delete_suggestion", normalized.AskBeforeDeleteSuggestion ? "true" : "false")
        };

        using (var conn = OpenConnection())
        using (var tx = conn.BeginTransaction())
        {
            foreach (var (key, val) in pairs)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO app_settings (key, value)
                    VALUES ($key, $val)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                    """;
                cmd.Parameters.AddWithValue("$key", key);
                cmd.Parameters.AddWithValue("$val", val);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        lock (_settingsLock)
        {
            _cachedSettings = normalized;
        }

        _notifier.NotifySettingsChanged();
        return normalized;
    }

    public SuggestionRecord AddSuggestion(CreateSuggestionRequest req)
    {
        var now = DateTime.UtcNow.ToString("O");
        var normalizedRepo = string.IsNullOrWhiteSpace(req.Repo) ? "unknown" : req.Repo.Trim();
        var normalizedRepoPath = string.IsNullOrWhiteSpace(req.RepoPath) ? null : req.RepoPath.Trim();
        var normalizedSessionId = string.IsNullOrWhiteSpace(req.SessionId) ? null : req.SessionId.Trim();
        var normalizedTitle = string.IsNullOrWhiteSpace(req.Title) ? "Code improvement suggestion" : req.Title.Trim();
        var normalizedHuman = req.HumanSummary?.Trim() ?? string.Empty;
        var normalizedAgent = req.AgentContext?.Trim() ?? string.Empty;
        var normalizedFiles = string.IsNullOrWhiteSpace(req.FilePaths) ? null : req.FilePaths.Trim();
        var normalizedSeverity = string.IsNullOrWhiteSpace(req.Severity) ? null : req.Severity.Trim().ToLowerInvariant();

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO suggestions (repo, repo_path, session_id, conversation_id, title, human_summary, agent_context, file_paths, severity, status, created_at, updated_at)
            VALUES ($repo, $repoPath, $sessionId, $convId, $title, $humanSummary, $agentContext, $filePaths, $severity, 'open', $now, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$repo", normalizedRepo);
        cmd.Parameters.AddWithValue("$repoPath", (object?)normalizedRepoPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sessionId", (object?)normalizedSessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$convId", (object?)req.ConversationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$title", normalizedTitle);
        cmd.Parameters.AddWithValue("$humanSummary", normalizedHuman);
        cmd.Parameters.AddWithValue("$agentContext", normalizedAgent);
        cmd.Parameters.AddWithValue("$filePaths", (object?)normalizedFiles ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$severity", (object?)normalizedSeverity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", now);

        var id = (long)cmd.ExecuteScalar()!;
        _notifier.NotifyChanged();

        return new SuggestionRecord(
            id,
            normalizedRepo,
            normalizedRepoPath,
            normalizedSessionId,
            req.ConversationId,
            normalizedTitle,
            normalizedHuman,
            normalizedAgent,
            normalizedFiles,
            normalizedSeverity,
            "open",
            now,
            now);
    }

    public IReadOnlyList<SuggestionRecord> GetSuggestionsByRepo(string repo)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, repo, repo_path, session_id, conversation_id, title, human_summary, agent_context, file_paths, severity, status, created_at, updated_at
            FROM suggestions
            WHERE repo = $repo
            ORDER BY CASE WHEN status = 'open' THEN 0 ELSE 1 END, id DESC;
            """;
        cmd.Parameters.AddWithValue("$repo", repo);

        var list = new List<SuggestionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadSuggestionRecord(reader));
        }
        return list;
    }

    public SuggestionRecord? GetSuggestion(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, repo, repo_path, session_id, conversation_id, title, human_summary, agent_context, file_paths, severity, status, created_at, updated_at
            FROM suggestions
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadSuggestionRecord(reader) : null;
    }

    public bool UpdateSuggestionStatus(long id, string status)
    {
        var now = DateTime.UtcNow.ToString("O");
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE suggestions
            SET status = $status, updated_at = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$now", now);
        var rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }
        return false;
    }

    public bool DeleteSuggestion(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM suggestions WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        var rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }
        return false;
    }

    private static SuggestionRecord ReadSuggestionRecord(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetInt64(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.GetString(10),
        reader.GetString(11),
        reader.GetString(12));

    private static void SeedBaselinePersonalDoc(SqliteConnection conn)
    {
        using var countCmd = conn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(1) FROM personal_docs;";
        var count = (long)(countCmd.ExecuteScalar() ?? 0L);
        if (count > 0)
        {
            using var renameCmd = conn.CreateCommand();
            renameCmd.CommandText = """
                UPDATE personal_docs
                SET name = 'Grooming.md'
                WHERE id = 1 AND name = 'Personal.md'
                  AND NOT EXISTS (SELECT 1 FROM personal_docs WHERE name = 'Grooming.md');
                """;
            renameCmd.ExecuteNonQuery();
            return;
        }

        const string baselinePersonalMd = """
            # Grooming

            Key domain and architectural principles for `ross-online-payments` to apply when grooming and designing stories:

            ## 1. Multi-Consumer API Design
            - `core-payments` is not built only for the current single consumer (`sales-payments` / `sales-payments-ui`).
            - Future consumers may integrate with `core-payments` and have broader requirements. Contracts and returned data should be designed with multiple consumers in mind rather than hardcoding only what the current UI happens to render today.

            ## 2. `AdditionalInformation` is a Normalized, PSP-Agnostic Record
            - `AdditionalInformation` (`apps/core-payments/common/AdditionalInformation.cs`) is a PSP-agnostic structure for returning payment metadata to consumers (via `GET /payments` and outbound webhook notifications).
            - Different PSPs use different vocabulary/field names for the same payment concepts (e.g., Adyen `cardSummary` vs. EveryPay `cc_details.last_four_digits`). Each PSP handler maps its provider-specific fields into our own canonical vocabulary on `AdditionalInformation` (such as `PaymentMethod`, `PaymentType`, `CardDetails`, `BankDetails`, etc.).
            - Consumers (such as the Frontend) inspect `paymentMethod` and `paymentType` to determine which canonical properties on `AdditionalInformation` are relevant to read and display after a payment is authorized or settled.

            ## 3. Redirect Flow (`/redirects` Endpoint)
            - When the PSP redirects to our system (`/<retailUnit>/redirects/<provider>`), the BE `/redirects` endpoint:
              1. Looks at the incoming PSP data, determines what to do, and remaps PSP-specific properties into our canonical domain model (`merchantReference`, `paymentReference`, `AdditionalInformation`, etc.).
              2. Updates the payment record in the database if needed.
              3. If it is a FE redirect, sends a Redirect `action` to the BFF so it can redirect the FE to the page that the PSP has sent (rather than returning a raw `302`).

            ## 4. Story Separation & Configuration
            - Keep `appsettings` configuration changes inside the story that requires them (e.g., adding a payment method to `appsettings.*.json` as part of the payment-methods story) so stories remain independently testable without every story depending on a separate config story.
            - Only split configuration into a dedicated story when it requires infrastructure or **Key Vault** secret changes.

            ## 5. "How to Test" Section in Stories
            - The **How to Test** section is written for **QA**, not developers.
            - Never include `dotnet test` or unit-test commands in **How to Test** (developers always run all tests before opening a PR, and CI blocks PRs if any test fails). Describe functional/API/environment verification steps that QA can execute.

            ## 6. Frontend (FE) Stories
            - Any FE stories we create must have status **"To be groomed"** and be assigned to **Patricio Vergara** (`accountId: 634fc63f928dc277b9030092`) unless told otherwise.
            - Keep FE stories thin and high-level—only describe what is needed to match the BE contract/changes. Never reference specific frontend files, components, or implementation details (those are decided by the FE lead, Patricio).
            """;

        var now = DateTime.UtcNow.ToString("O");
        using var insertCmd = conn.CreateCommand();
        insertCmd.CommandText = """
            INSERT INTO personal_docs (name, content, is_enabled, created_at, updated_at)
            VALUES ('Grooming.md', $content, 1, $now, $now);
            """;
        insertCmd.Parameters.AddWithValue("$content", baselinePersonalMd.Replace("\r\n", "\n"));
        insertCmd.Parameters.AddWithValue("$now", now);
        insertCmd.ExecuteNonQuery();
    }

    public static string NormalizePersonalDocName(string? rawName)
    {
        var trimmed = (rawName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            trimmed = "Untitled.md";
        }
        if (!trimmed.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            trimmed += ".md";
        }
        return trimmed;
    }

    public IReadOnlyList<PersonalDocRecord> GetPersonalDocs(bool enabledOnly = false)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = enabledOnly
            ? """
              SELECT id, name, content, is_enabled, created_at, updated_at
              FROM personal_docs
              WHERE is_enabled = 1
              ORDER BY id ASC;
              """
            : """
              SELECT id, name, content, is_enabled, created_at, updated_at
              FROM personal_docs
              ORDER BY id ASC;
              """;

        var list = new List<PersonalDocRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadPersonalDocRecord(reader));
        }
        return list;
    }

    public PersonalDocRecord? GetPersonalDoc(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, content, is_enabled, created_at, updated_at
            FROM personal_docs
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadPersonalDocRecord(reader) : null;
    }

    public PersonalDocRecord CreatePersonalDoc(CreatePersonalDocRequest req)
    {
        var now = DateTime.UtcNow.ToString("O");
        var normalizedName = NormalizePersonalDocName(req.Name);
        var content = req.Content ?? $"# {Path.GetFileNameWithoutExtension(normalizedName)}\n\n";

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO personal_docs (name, content, is_enabled, created_at, updated_at)
            VALUES ($name, $content, $isEnabled, $now, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$name", normalizedName);
        cmd.Parameters.AddWithValue("$content", content);
        cmd.Parameters.AddWithValue("$isEnabled", req.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", now);

        var id = (long)cmd.ExecuteScalar()!;
        _notifier.NotifyChanged();

        return new PersonalDocRecord(id, normalizedName, content, req.IsEnabled, now, now);
    }

    public PersonalDocRecord? UpdatePersonalDoc(long id, UpdatePersonalDocRequest req)
    {
        var existing = GetPersonalDoc(id);
        if (existing is null)
        {
            return null;
        }

        var now = DateTime.UtcNow.ToString("O");
        var newName = req.Name is not null ? NormalizePersonalDocName(req.Name) : existing.Name;
        var newContent = req.Content ?? existing.Content;
        var newEnabled = req.IsEnabled ?? existing.IsEnabled;

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE personal_docs
            SET name = $name, content = $content, is_enabled = $isEnabled, updated_at = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$name", newName);
        cmd.Parameters.AddWithValue("$content", newContent);
        cmd.Parameters.AddWithValue("$isEnabled", newEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();

        _notifier.NotifyChanged();
        return new PersonalDocRecord(id, newName, newContent, newEnabled, existing.CreatedAt, now);
    }

    public bool DeletePersonalDoc(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM personal_docs WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        var rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }
        return false;
    }

    public IReadOnlyList<PersonalDocResolutionRecord> GetPersonalDocResolutions(string? repo = null)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        if (!string.IsNullOrWhiteSpace(repo))
        {
            cmd.CommandText = """
                SELECT id, doc_id, repo, personal_statement, agents_statement, winner, updated_at
                FROM personal_doc_resolutions
                WHERE repo = $repo OR repo = ''
                ORDER BY id DESC;
                """;
            cmd.Parameters.AddWithValue("$repo", repo.Trim());
        }
        else
        {
            cmd.CommandText = """
                SELECT id, doc_id, repo, personal_statement, agents_statement, winner, updated_at
                FROM personal_doc_resolutions
                ORDER BY id DESC;
                """;
        }

        var list = new List<PersonalDocResolutionRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PersonalDocResolutionRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6)));
        }
        return list;
    }

    public PersonalDocResolutionRecord SavePersonalDocResolution(SavePersonalDocResolutionRequest req)
    {
        var now = DateTime.UtcNow.ToString("O");
        var repo = req.Repo?.Trim() ?? string.Empty;
        var pStmt = req.PersonalStatement.Trim();
        var aStmt = req.AgentsStatement?.Trim() ?? string.Empty;
        var winner = string.Equals(req.Winner, "agents", StringComparison.OrdinalIgnoreCase) ? "agents" : "personal";

        using var conn = OpenConnection();
        using var delCmd = conn.CreateCommand();
        delCmd.CommandText = """
            DELETE FROM personal_doc_resolutions
            WHERE doc_id = $docId
              AND personal_statement = $pStmt
              AND (agents_statement = $aStmt OR $aStmt = '');
            """;
        delCmd.Parameters.AddWithValue("$docId", req.DocId);
        delCmd.Parameters.AddWithValue("$pStmt", pStmt);
        delCmd.Parameters.AddWithValue("$aStmt", aStmt);
        delCmd.ExecuteNonQuery();

        using var insCmd = conn.CreateCommand();
        insCmd.CommandText = """
            INSERT INTO personal_doc_resolutions (doc_id, repo, personal_statement, agents_statement, winner, updated_at)
            VALUES ($docId, $repo, $pStmt, $aStmt, $winner, $now);
            SELECT last_insert_rowid();
            """;
        insCmd.Parameters.AddWithValue("$docId", req.DocId);
        insCmd.Parameters.AddWithValue("$repo", repo);
        insCmd.Parameters.AddWithValue("$pStmt", pStmt);
        insCmd.Parameters.AddWithValue("$aStmt", aStmt);
        insCmd.Parameters.AddWithValue("$winner", winner);
        insCmd.Parameters.AddWithValue("$now", now);

        var id = (long)insCmd.ExecuteScalar()!;
        _notifier.NotifyChanged();

        return new PersonalDocResolutionRecord(id, req.DocId, repo, pStmt, aStmt, winner, now);
    }

    public bool DeletePersonalDocResolution(long id)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM personal_doc_resolutions WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        var rows = cmd.ExecuteNonQuery();
        if (rows > 0)
        {
            _notifier.NotifyChanged();
            return true;
        }
        return false;
    }

    private static PersonalDocRecord ReadPersonalDocRecord(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt64(3) != 0,
        reader.GetString(4),
        reader.GetString(5));

    private static string FirstLinePreview(string text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Untitled Session";
        var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "Untitled Session";
        return firstLine.Length <= maxLen ? firstLine : firstLine[..maxLen] + "…";
    }
}
