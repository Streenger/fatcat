/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;
using System.Data;
using System.IO;

namespace TinyOPDS.Data
{
    public sealed class UserRepository : IDisposable
    {
        private const string CreateUsersSchema = @"
            CREATE TABLE IF NOT EXISTS Users (
                ID INTEGER PRIMARY KEY AUTOINCREMENT,
                Email TEXT NOT NULL UNIQUE COLLATE NOCASE,
                DisplayName TEXT NOT NULL,
                PasswordHash TEXT NOT NULL,
                PasswordSalt TEXT NOT NULL,
                KdfSalt TEXT NOT NULL,
                EmailVerified INTEGER NOT NULL DEFAULT 0,
                CreatedAt INTEGER NOT NULL,
                LastLoginAt INTEGER
            );
            CREATE TABLE IF NOT EXISTS UserSessions (
                TokenHash TEXT PRIMARY KEY,
                UserID INTEGER NOT NULL,
                IpAddress TEXT,
                UserAgent TEXT,
                CreatedAt INTEGER NOT NULL,
                ExpiresAt INTEGER NOT NULL,
                FOREIGN KEY (UserID) REFERENCES Users(ID) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS UserTokens (
                TokenHash TEXT PRIMARY KEY,
                UserID INTEGER NOT NULL,
                TokenType TEXT NOT NULL,
                ExpiresAt INTEGER NOT NULL,
                Used INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (UserID) REFERENCES Users(ID) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS UserShelf (
                UserID INTEGER NOT NULL,
                BookID TEXT NOT NULL,
                IsReading INTEGER NOT NULL DEFAULT 0,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                IsToDownload INTEGER NOT NULL DEFAULT 0,
                UpdatedAt INTEGER NOT NULL,
                PRIMARY KEY (UserID, BookID),
                FOREIGN KEY (UserID) REFERENCES Users(ID) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS UserBookState (
                UserID INTEGER NOT NULL,
                BookID TEXT NOT NULL,
                EncryptedPayload TEXT NOT NULL,
                Iv TEXT NOT NULL,
                UpdatedAt INTEGER NOT NULL,
                PRIMARY KEY (UserID, BookID),
                FOREIGN KEY (UserID) REFERENCES Users(ID) ON DELETE CASCADE
            );
            CREATE TABLE IF NOT EXISTS UserUploads (
                ID INTEGER PRIMARY KEY AUTOINCREMENT,
                UserID INTEGER NOT NULL,
                BookID TEXT,
                OriginalFileName TEXT NOT NULL,
                StoredPath TEXT NOT NULL,
                Format TEXT NOT NULL,
                FileSize INTEGER NOT NULL,
                ContentHash TEXT,
                Status TEXT NOT NULL,
                CreatedAt INTEGER NOT NULL,
                ProcessedAt INTEGER,
                FOREIGN KEY (UserID) REFERENCES Users(ID) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_usersessions_user ON UserSessions(UserID);
            CREATE INDEX IF NOT EXISTS idx_usersessions_expires ON UserSessions(ExpiresAt);
            CREATE INDEX IF NOT EXISTS idx_usershelf_user ON UserShelf(UserID);
            CREATE INDEX IF NOT EXISTS idx_useruploads_user ON UserUploads(UserID);
            CREATE INDEX IF NOT EXISTS idx_useruploads_status ON UserUploads(Status);
            CREATE INDEX IF NOT EXISTS idx_useruploads_book ON UserUploads(BookID);
            CREATE INDEX IF NOT EXISTS idx_useruploads_hash ON UserUploads(ContentHash);";

        private readonly string dbFilePath;
        private readonly string connectionString;
        private readonly object dbLock = new object();
        private IDbConnection connection;
        private bool disposed;

        public UserRepository(string databasePath)
        {
            if (string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException("Database path is required.", "databasePath");

            string dir = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            dbFilePath = databasePath;
            connectionString = string.Format("Data Source={0};Version=3;", databasePath);
            EnsureOpen();
            ExecuteNonQuery(CreateUsersSchema);
        }

        /// <summary>
        /// One-time non-destructive migration of User* tables from legacy books.sqlite into users.sqlite.
        /// Runs only when users.sqlite has 0 users and legacy books.sqlite contains at least 1 user row.
        /// </summary>
        public void MigrateLegacyTablesIfNeeded(string legacyDbPath)
        {
            if (string.IsNullOrWhiteSpace(legacyDbPath) || !File.Exists(legacyDbPath))
                return;

            lock (dbLock)
            {
                EnsureOpen();
                using (var chk = connection.CreateCommand())
                {
                    chk.CommandText = "SELECT COUNT(*) FROM Users;";
                    if (Convert.ToInt64(chk.ExecuteScalar()) > 0)
                        return;
                }

                string srcPath;
                string dstPath;
                try
                {
                    srcPath = Path.GetFullPath(legacyDbPath);
                    dstPath = Path.GetFullPath(dbFilePath);
                }
                catch { srcPath = legacyDbPath; dstPath = string.Empty; }

                if (!string.IsNullOrEmpty(dstPath) && string.Equals(srcPath, dstPath, StringComparison.OrdinalIgnoreCase))
                    return;

                try
                {
                    using (var srcConn = SqliteConnectionFactory.CreateConnection(string.Format("Data Source={0};Version=3;Read Only=True;", legacyDbPath)))
                    {
                        srcConn.Open();
                        using (var hasUsers = srcConn.CreateCommand())
                        {
                            hasUsers.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='Users';";
                            if (Convert.ToInt64(hasUsers.ExecuteScalar()) == 0)
                                return;
                        }
                        using (var cntUsers = srcConn.CreateCommand())
                        {
                            cntUsers.CommandText = "SELECT COUNT(*) FROM Users;";
                            if (Convert.ToInt64(cntUsers.ExecuteScalar()) == 0)
                                return;
                        }

                        var tableCopies = new[]
                        {
                            new { Table = "Users", Cols = "ID, Email, DisplayName, PasswordHash, PasswordSalt, KdfSalt, EmailVerified, CreatedAt, LastLoginAt" },
                            new { Table = "UserSessions", Cols = "TokenHash, UserID, IpAddress, UserAgent, CreatedAt, ExpiresAt" },
                            new { Table = "UserTokens", Cols = "TokenHash, UserID, TokenType, ExpiresAt, Used" },
                            new { Table = "UserShelf", Cols = "UserID, BookID, IsReading, IsFavorite, IsToDownload, UpdatedAt" },
                            new { Table = "UserBookState", Cols = "UserID, BookID, EncryptedPayload, Iv, UpdatedAt" },
                            new { Table = "UserUploads", Cols = "ID, UserID, BookID, OriginalFileName, StoredPath, Format, FileSize, ContentHash, Status, CreatedAt, ProcessedAt" }
                        };

                        int migratedUsers = 0;
                        using (var tx = connection.BeginTransaction())
                        {
                            foreach (var spec in tableCopies)
                            {
                                using (var exists = srcConn.CreateCommand())
                                {
                                    exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@t;";
                                    AddParams(exists, new object[] { "@t", spec.Table });
                                    if (Convert.ToInt64(exists.ExecuteScalar()) == 0)
                                        continue;
                                }

                                using (var readCmd = srcConn.CreateCommand())
                                {
                                    readCmd.CommandText = "SELECT " + spec.Cols + " FROM " + spec.Table + ";";
                                    string[] colNames = spec.Cols.Split(',');
                                    string[] paramPlaceholders = new string[colNames.Length];
                                    for (int i = 0; i < colNames.Length; i++)
                                        paramPlaceholders[i] = "@p" + i;

                                    string insertSql = "INSERT OR IGNORE INTO " + spec.Table + " (" + spec.Cols + ") VALUES (" + string.Join(", ", paramPlaceholders) + ");";
                                    using (var insCmd = connection.CreateCommand())
                                    {
                                        insCmd.Transaction = tx;
                                        insCmd.CommandText = insertSql;
                                        for (int i = 0; i < colNames.Length; i++)
                                        {
                                            var p = insCmd.CreateParameter();
                                            p.ParameterName = paramPlaceholders[i];
                                            p.Value = DBNull.Value;
                                            insCmd.Parameters.Add(p);
                                        }
                                        insCmd.Prepare();

                                        using (var reader = readCmd.ExecuteReader())
                                        {
                                            while (reader.Read())
                                            {
                                                for (int i = 0; i < colNames.Length; i++)
                                                    ((IDbDataParameter)insCmd.Parameters[i]).Value = reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i);
                                                insCmd.ExecuteNonQuery();
                                                if (spec.Table == "Users") migratedUsers++;
                                            }
                                        }
                                    }
                                }
                            }
                            tx.Commit();
                        }

                        if (migratedUsers > 0)
                            Log.WriteLine(LogLevel.Info, "UserRepository: migrated {0} user(s) from legacy books.sqlite to users.sqlite", migratedUsers);
                    }
                }
                catch (Exception ex)
                {
                    Log.WriteLine(LogLevel.Warning, "UserRepository: legacy migration skipped: {0}", ex.Message);
                }
            }
        }

        private void EnsureOpen()
        {
            if (connection == null)
            {
                connection = SqliteConnectionFactory.CreateConnection(connectionString);
                connection.Open();
                ExecuteNonQuery("PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;");
            }
            else if (connection.State != ConnectionState.Open)
            {
                connection.Open();
            }
        }

        private void ExecuteNonQuery(string sql, params object[] nameValuePairs)
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = sql;
                AddParams(cmd, nameValuePairs);
                cmd.ExecuteNonQuery();
            }
        }

        private static void AddParams(IDbCommand cmd, object[] pairs)
        {
            if (pairs == null) return;
            for (int i = 0; i + 1 < pairs.Length; i += 2)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = (string)pairs[i];
                p.Value = pairs[i + 1] ?? DBNull.Value;
                cmd.Parameters.Add(p);
            }
        }

        public UserRecord CreateUser(string email, string displayName, string passwordHash, string passwordSalt, string kdfSalt, bool emailVerified)
        {
            long now = DateTime.UtcNow.Ticks;
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        INSERT INTO Users (Email, DisplayName, PasswordHash, PasswordSalt, KdfSalt, EmailVerified, CreatedAt)
                        VALUES (@e, @d, @h, @ps, @ks, @v, @c);
                        SELECT last_insert_rowid();";
                    AddParams(cmd, new object[] {
                        "@e", email.Trim().ToLowerInvariant(),
                        "@d", displayName.Trim(),
                        "@h", passwordHash,
                        "@ps", passwordSalt,
                        "@ks", kdfSalt,
                        "@v", emailVerified ? 1 : 0,
                        "@c", now
                    });
                    long id = Convert.ToInt64(cmd.ExecuteScalar());
                    return new UserRecord
                    {
                        Id = id,
                        Email = email.Trim().ToLowerInvariant(),
                        DisplayName = displayName.Trim(),
                        PasswordHash = passwordHash,
                        PasswordSalt = passwordSalt,
                        KdfSalt = kdfSalt,
                        EmailVerified = emailVerified,
                        CreatedAtTicks = now
                    };
                }
            }
        }

        public UserRecord GetUserByEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT ID, Email, DisplayName, PasswordHash, PasswordSalt, KdfSalt, EmailVerified, CreatedAt, LastLoginAt FROM Users WHERE Email = @e COLLATE NOCASE LIMIT 1;";
                    AddParams(cmd, new object[] { "@e", email.Trim().ToLowerInvariant() });
                    using (var r = cmd.ExecuteReader())
                        return r.Read() ? ReadUser(r) : null;
                }
            }
        }

        public UserRecord GetUserById(long id)
        {
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT ID, Email, DisplayName, PasswordHash, PasswordSalt, KdfSalt, EmailVerified, CreatedAt, LastLoginAt FROM Users WHERE ID = @id LIMIT 1;";
                    AddParams(cmd, new object[] { "@id", id });
                    using (var r = cmd.ExecuteReader())
                        return r.Read() ? ReadUser(r) : null;
                }
            }
        }

        public List<UserRecord> GetUsers(string emailFilter = null, int limit = 500)
        {
            var list = new List<UserRecord>();
            string f = (emailFilter ?? string.Empty).Trim();
            string like = "%" + f + "%";
            if (limit < 1) limit = 1;
            if (limit > 5000) limit = 5000;

            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    if (string.IsNullOrEmpty(f))
                    {
                        cmd.CommandText = "SELECT ID, Email, DisplayName, PasswordHash, PasswordSalt, KdfSalt, EmailVerified, CreatedAt, LastLoginAt FROM Users ORDER BY LastLoginAt DESC, CreatedAt DESC LIMIT @lim;";
                        AddParams(cmd, new object[] { "@lim", limit });
                    }
                    else
                    {
                        cmd.CommandText = "SELECT ID, Email, DisplayName, PasswordHash, PasswordSalt, KdfSalt, EmailVerified, CreatedAt, LastLoginAt FROM Users WHERE Email LIKE @like COLLATE NOCASE OR DisplayName LIKE @like COLLATE NOCASE ORDER BY LastLoginAt DESC, CreatedAt DESC LIMIT @lim;";
                        AddParams(cmd, new object[] { "@like", like, "@lim", limit });
                    }
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                            list.Add(ReadUser(r));
                    }
                }
            }
            return list;
        }

        private static UserRecord ReadUser(IDataReader r)
        {
            return new UserRecord
            {
                Id = r.GetInt64(0),
                Email = r.GetString(1),
                DisplayName = r.GetString(2),
                PasswordHash = r.GetString(3),
                PasswordSalt = r.GetString(4),
                KdfSalt = r.GetString(5),
                EmailVerified = r.GetInt32(6) != 0,
                CreatedAtTicks = r.GetInt64(7),
                LastLoginAtTicks = r.IsDBNull(8) ? (long?)null : r.GetInt64(8)
            };
        }

        public void UpdateLastLogin(long userId)
        {
            lock (dbLock)
            {
                EnsureOpen();
                ExecuteNonQuery("UPDATE Users SET LastLoginAt = @t WHERE ID = @id;", "@t", DateTime.UtcNow.Ticks, "@id", userId);
            }
        }

        public void MarkEmailVerified(long userId)
        {
            lock (dbLock)
            {
                EnsureOpen();
                ExecuteNonQuery("UPDATE Users SET EmailVerified = 1 WHERE ID = @id;", "@id", userId);
            }
        }

        public void ResetUserPassword(long userId, string passwordHash, string passwordSalt, string newKdfSalt, bool clearEncryptedState)
        {
            lock (dbLock)
            {
                EnsureOpen();
                using (var tx = connection.BeginTransaction())
                {
                    ExecuteNonQuery(
                        "UPDATE Users SET PasswordHash = @h, PasswordSalt = @ps, KdfSalt = @ks WHERE ID = @id;",
                        "@h", passwordHash, "@ps", passwordSalt, "@ks", newKdfSalt, "@id", userId);
                    ExecuteNonQuery("DELETE FROM UserSessions WHERE UserID = @id;", "@id", userId);
                    if (clearEncryptedState)
                        ExecuteNonQuery("DELETE FROM UserBookState WHERE UserID = @id;", "@id", userId);
                    tx.Commit();
                }
            }
        }

        // --- Sessions ---

        public void CreateSession(string tokenHash, long userId, string ip, string userAgent, TimeSpan ttl)
        {
            long now = DateTime.UtcNow.Ticks;
            long exp = DateTime.UtcNow.Add(ttl).Ticks;
            lock (dbLock)
            {
                EnsureOpen();
                ExecuteNonQuery(
                    "INSERT INTO UserSessions (TokenHash, UserID, IpAddress, UserAgent, CreatedAt, ExpiresAt) VALUES (@t, @u, @ip, @ua, @c, @e);",
                    "@t", tokenHash, "@u", userId, "@ip", ip ?? "", "@ua", (userAgent ?? "").Length > 255 ? userAgent.Substring(0, 255) : (userAgent ?? ""), "@c", now, "@e", exp);
            }
        }

        public UserRecord GetUserBySessionHash(string tokenHash)
        {
            if (string.IsNullOrWhiteSpace(tokenHash)) return null;
            long now = DateTime.UtcNow.Ticks;
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT u.ID, u.Email, u.DisplayName, u.PasswordHash, u.PasswordSalt, u.KdfSalt, u.EmailVerified, u.CreatedAt, u.LastLoginAt
                        FROM UserSessions s
                        JOIN Users u ON u.ID = s.UserID
                        WHERE s.TokenHash = @t AND s.ExpiresAt > @now
                        LIMIT 1;";
                    AddParams(cmd, new object[] { "@t", tokenHash, "@now", now });
                    using (var r = cmd.ExecuteReader())
                        return r.Read() ? ReadUser(r) : null;
                }
            }
        }

        public void DeleteSession(string tokenHash)
        {
            if (string.IsNullOrWhiteSpace(tokenHash)) return;
            lock (dbLock)
            {
                EnsureOpen();
                ExecuteNonQuery("DELETE FROM UserSessions WHERE TokenHash = @t;", "@t", tokenHash);
            }
        }

        public int PruneExpiredSessions()
        {
            long now = DateTime.UtcNow.Ticks;
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "DELETE FROM UserSessions WHERE ExpiresAt <= @now; DELETE FROM UserTokens WHERE ExpiresAt <= @now OR Used = 1;";
                    AddParams(cmd, new object[] { "@now", now });
                    return cmd.ExecuteNonQuery();
                }
            }
        }

        // --- Verify / Reset Tokens ---

        public void CreateToken(string tokenHash, long userId, string tokenType, TimeSpan ttl)
        {
            long exp = DateTime.UtcNow.Add(ttl).Ticks;
            lock (dbLock)
            {
                EnsureOpen();
                ExecuteNonQuery(
                    "INSERT INTO UserTokens (TokenHash, UserID, TokenType, ExpiresAt, Used) VALUES (@t, @u, @ty, @e, 0);",
                    "@t", tokenHash, "@u", userId, "@ty", tokenType, "@e", exp);
            }
        }

        public long? ConsumeToken(string tokenHash, string expectedType)
        {
            if (string.IsNullOrWhiteSpace(tokenHash)) return null;
            long now = DateTime.UtcNow.Ticks;
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT UserID FROM UserTokens WHERE TokenHash = @t AND TokenType = @ty AND Used = 0 AND ExpiresAt > @now LIMIT 1;";
                    AddParams(cmd, new object[] { "@t", tokenHash, "@ty", expectedType, "@now", now });
                    object val = cmd.ExecuteScalar();
                    if (val == null || val == DBNull.Value) return null;
                    ExecuteNonQuery("UPDATE UserTokens SET Used = 1 WHERE TokenHash = @t;", "@t", tokenHash);
                    return Convert.ToInt64(val);
                }
            }
        }

        // --- Shelf ---

        public void SetShelfFlags(long userId, string bookId, bool isReading, bool isFavorite, bool isToDownload)
        {
            lock (dbLock)
            {
                EnsureOpen();
                if (!isReading && !isFavorite && !isToDownload)
                {
                    ExecuteNonQuery("DELETE FROM UserShelf WHERE UserID = @u AND BookID = @b;", "@u", userId, "@b", bookId);
                    return;
                }
                ExecuteNonQuery(@"
                    INSERT INTO UserShelf (UserID, BookID, IsReading, IsFavorite, IsToDownload, UpdatedAt)
                    VALUES (@u, @b, @r, @f, @d, @t)
                    ON CONFLICT(UserID, BookID) DO UPDATE SET
                        IsReading = excluded.IsReading,
                        IsFavorite = excluded.IsFavorite,
                        IsToDownload = excluded.IsToDownload,
                        UpdatedAt = excluded.UpdatedAt;",
                    "@u", userId, "@b", bookId,
                    "@r", isReading ? 1 : 0, "@f", isFavorite ? 1 : 0, "@d", isToDownload ? 1 : 0,
                    "@t", DateTime.UtcNow.Ticks);
            }
        }

        public UserShelfEntry GetShelfEntry(long userId, string bookId)
        {
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT UserID, BookID, IsReading, IsFavorite, IsToDownload, UpdatedAt FROM UserShelf WHERE UserID = @u AND BookID = @b LIMIT 1;";
                    AddParams(cmd, new object[] { "@u", userId, "@b", bookId });
                    using (var r = cmd.ExecuteReader())
                        return r.Read() ? ReadShelfEntry(r) : null;
                }
            }
        }

        public List<UserShelfEntry> GetShelf(long userId, string filterTag)
        {
            var result = new List<UserShelfEntry>();
            string where = "WHERE UserID = @u";
            if (filterTag == "reading") where += " AND IsReading = 1";
            else if (filterTag == "favorite") where += " AND IsFavorite = 1";
            else if (filterTag == "download") where += " AND IsToDownload = 1";

            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT UserID, BookID, IsReading, IsFavorite, IsToDownload, UpdatedAt FROM UserShelf " + where + " ORDER BY UpdatedAt DESC;";
                    AddParams(cmd, new object[] { "@u", userId });
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read()) result.Add(ReadShelfEntry(r));
                    }
                }
            }
            return result;
        }

        private static UserShelfEntry ReadShelfEntry(IDataReader r)
        {
            return new UserShelfEntry
            {
                UserId = r.GetInt64(0),
                BookId = r.GetString(1),
                IsReading = r.GetInt32(2) != 0,
                IsFavorite = r.GetInt32(3) != 0,
                IsToDownload = r.GetInt32(4) != 0,
                UpdatedAtTicks = r.GetInt64(5)
            };
        }

        // --- Encrypted Book State (E2EE blob) ---

        public void SaveBookState(long userId, string bookId, string encryptedPayload, string iv)
        {
            lock (dbLock)
            {
                EnsureOpen();
                ExecuteNonQuery(@"
                    INSERT INTO UserBookState (UserID, BookID, EncryptedPayload, Iv, UpdatedAt)
                    VALUES (@u, @b, @p, @iv, @t)
                    ON CONFLICT(UserID, BookID) DO UPDATE SET
                        EncryptedPayload = excluded.EncryptedPayload,
                        Iv = excluded.Iv,
                        UpdatedAt = excluded.UpdatedAt;",
                    "@u", userId, "@b", bookId, "@p", encryptedPayload ?? "", "@iv", iv ?? "", "@t", DateTime.UtcNow.Ticks);
            }
        }

        public UserBookStateEntry GetBookState(long userId, string bookId)
        {
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT UserID, BookID, EncryptedPayload, Iv, UpdatedAt FROM UserBookState WHERE UserID = @u AND BookID = @b LIMIT 1;";
                    AddParams(cmd, new object[] { "@u", userId, "@b", bookId });
                    using (var r = cmd.ExecuteReader())
                    {
                        if (!r.Read()) return null;
                        return new UserBookStateEntry
                        {
                            UserId = r.GetInt64(0),
                            BookId = r.GetString(1),
                            EncryptedPayload = r.GetString(2),
                            Iv = r.GetString(3),
                            UpdatedAtTicks = r.GetInt64(4)
                        };
                    }
                }
            }
        }

        // --- Uploads ---

        public long AddUpload(UserUploadRecord u)
        {
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        INSERT INTO UserUploads (UserID, BookID, OriginalFileName, StoredPath, Format, FileSize, ContentHash, Status, CreatedAt)
                        VALUES (@uid, @bid, @fn, @sp, @fmt, @sz, @h, @st, @c);
                        SELECT last_insert_rowid();";
                    AddParams(cmd, new object[] {
                        "@uid", u.UserId, "@bid", u.BookId, "@fn", u.OriginalFileName,
                        "@sp", u.StoredPath, "@fmt", u.Format, "@sz", u.FileSize,
                        "@h", u.ContentHash, "@st", u.Status, "@c", u.CreatedAtTicks
                    });
                    return Convert.ToInt64(cmd.ExecuteScalar());
                }
            }
        }

        public bool ExistsUploadByHash(string contentHash)
        {
            if (string.IsNullOrWhiteSpace(contentHash)) return false;
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT 1 FROM UserUploads WHERE ContentHash = @h AND Status != 'rejected' LIMIT 1;";
                    AddParams(cmd, new object[] { "@h", contentHash });
                    return cmd.ExecuteScalar() != null;
                }
            }
        }

        public List<UserUploadRecord> GetUploadsByUser(long userId)
        {
            var list = new List<UserUploadRecord>();
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT ID, UserID, BookID, OriginalFileName, StoredPath, Format, FileSize, ContentHash, Status, CreatedAt, ProcessedAt FROM UserUploads WHERE UserID = @u ORDER BY CreatedAt DESC;";
                    AddParams(cmd, new object[] { "@u", userId });
                    using (var r = cmd.ExecuteReader())
                    {
                        while (r.Read()) list.Add(ReadUpload(r));
                    }
                }
            }
            return list;
        }

        public int CountPendingUploads()
        {
            lock (dbLock)
            {
                EnsureOpen();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM UserUploads WHERE Status = 'pending';";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }
            }
        }

        private static UserUploadRecord ReadUpload(IDataReader r)
        {
            return new UserUploadRecord
            {
                Id = r.GetInt64(0),
                UserId = r.GetInt64(1),
                BookId = r.IsDBNull(2) ? null : r.GetString(2),
                OriginalFileName = r.GetString(3),
                StoredPath = r.GetString(4),
                Format = r.GetString(5),
                FileSize = r.GetInt64(6),
                ContentHash = r.IsDBNull(7) ? null : r.GetString(7),
                Status = r.GetString(8),
                CreatedAtTicks = r.GetInt64(9),
                ProcessedAtTicks = r.IsDBNull(10) ? (long?)null : r.GetInt64(10)
            };
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            lock (dbLock)
            {
                try { connection?.Dispose(); } catch { }
                connection = null;
            }
        }
    }
}
