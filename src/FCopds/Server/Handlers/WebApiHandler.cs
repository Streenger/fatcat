/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TinyOPDS.Data;

namespace TinyOPDS.Server
{
    public sealed class WebApiHandler
    {
        public bool HandleGet(HttpProcessor processor, string rawUrl)
        {
            string path;
            NameValueCollection query = ParseUrl(rawUrl, out path);

            if (path.Equals("/api/catalog/meta", StringComparison.OrdinalIgnoreCase))
            {
                HandleMeta(processor);
                return true;
            }
            if (path.Equals("/api/catalog/authors", StringComparison.OrdinalIgnoreCase))
            {
                HandleAuthors(processor, query);
                return true;
            }
            if (path.Equals("/api/catalog/sequences", StringComparison.OrdinalIgnoreCase))
            {
                HandleSequences(processor, query);
                return true;
            }
            if (path.Equals("/api/catalog/genres", StringComparison.OrdinalIgnoreCase))
            {
                HandleGenres(processor, query);
                return true;
            }
            if (path.Equals("/api/catalog/books", StringComparison.OrdinalIgnoreCase))
            {
                HandleBooks(processor, query);
                return true;
            }
            if (path.StartsWith("/api/catalog/book/", StringComparison.OrdinalIgnoreCase))
            {
                string id = Uri.UnescapeDataString(path.Substring("/api/catalog/book/".Length));
                HandleBookDetails(processor, id);
                return true;
            }
            if (path.Equals("/api/auth/me", StringComparison.OrdinalIgnoreCase))
            {
                HandleAuthMe(processor);
                return true;
            }
            if (path.Equals("/api/auth/verify", StringComparison.OrdinalIgnoreCase))
            {
                HandleVerifyEmail(processor, query["token"]);
                return true;
            }
            if (path.Equals("/api/shelf", StringComparison.OrdinalIgnoreCase))
            {
                HandleGetShelf(processor, query["tag"]);
                return true;
            }
            if (path.StartsWith("/api/books/state/", StringComparison.OrdinalIgnoreCase))
            {
                string id = Uri.UnescapeDataString(path.Substring("/api/books/state/".Length));
                HandleGetBookState(processor, id);
                return true;
            }
            if (path.Equals("/api/books/my-uploads", StringComparison.OrdinalIgnoreCase))
            {
                HandleMyUploads(processor);
                return true;
            }
            if (path.Equals("/api/help", StringComparison.OrdinalIgnoreCase))
            {
                HandleHelp(processor);
                return true;
            }

            WriteJson(processor, 404, "Not Found", new { error = "API endpoint not found." });
            return true;
        }

        public bool HandlePost(HttpProcessor processor, string rawUrl, Stream bodyStream)
        {
            string path;
            ParseUrl(rawUrl, out path);

            if (path.Equals("/api/books/upload", StringComparison.OrdinalIgnoreCase))
            {
                HandleUpload(processor, bodyStream);
                return true;
            }

            string body = string.Empty;
            using (var sr = new StreamReader(bodyStream, Encoding.UTF8, false, 4096, true))
                body = sr.ReadToEnd();

            JObject json = ParseJsonBody(body);

            if (path.Equals("/api/auth/register", StringComparison.OrdinalIgnoreCase))
            {
                HandleRegister(processor, json);
                return true;
            }
            if (path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase))
            {
                HandleLogin(processor, json);
                return true;
            }
            if (path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase))
            {
                HandleLogout(processor);
                return true;
            }
            if (path.Equals("/api/auth/forgot", StringComparison.OrdinalIgnoreCase))
            {
                HandleForgot(processor, json);
                return true;
            }
            if (path.Equals("/api/auth/reset", StringComparison.OrdinalIgnoreCase))
            {
                HandleReset(processor, json);
                return true;
            }
            if (path.Equals("/api/shelf/toggle", StringComparison.OrdinalIgnoreCase))
            {
                HandleToggleShelf(processor, json);
                return true;
            }
            if (path.StartsWith("/api/books/state/", StringComparison.OrdinalIgnoreCase))
            {
                string id = Uri.UnescapeDataString(path.Substring("/api/books/state/".Length));
                HandleSaveBookState(processor, id, json);
                return true;
            }

            WriteJson(processor, 404, "Not Found", new { error = "API endpoint not found." });
            return true;
        }

        private void HandleMeta(HttpProcessor processor)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            SmtpSettings smtp = SmtpSettings.FromAppSettings();
            WriteJson(processor, 200, "OK", new
            {
                appName = "FatCatOPDS",
                version = "1.1.0.1",
                author = "@Rid_Streenger",
                libraryName = Properties.Settings.Default.ServerName ?? "Home library",
                booksCount = Library.Count,
                authorsCount = Library.AuthorsCount,
                sequencesCount = Library.SequencesCount,
                darkTheme = Properties.Settings.Default.DarkThemeOnWeb,
                smtpConfigured = smtp.IsConfigured,
                maxUploadSizeMb = Math.Max(1, Properties.Settings.Default.MaxUploadSizeMB > 0 ? Properties.Settings.Default.MaxUploadSizeMB : 50),
                user = ToUserDto(user)
            });
        }

        private void HandleAuthors(HttpProcessor processor, NameValueCollection query)
        {
            string filter = (query["filter"] ?? string.Empty).Trim();
            int limit = Clamp(ParseInt(query["limit"], 200), 1, 500);
            int offset = Math.Max(0, ParseInt(query["offset"], 0));

            List<string> authors;
            if (!string.IsNullOrEmpty(filter))
                authors = Library.GetAuthorsByName(filter, true) ?? new List<string>();
            else
                authors = Library.Authors ?? new List<string>();

            var filtered = string.IsNullOrEmpty(filter)
                ? authors
                : authors.Where(a => a.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            if (filtered.Count == 0 && authors.Count > 0)
                filtered = authors;

            var pageNames = filtered.Skip(offset).Take(limit).ToList();
            var countsMap = Library.GetBooksByAuthorsCountBatch(pageNames);
            var page = pageNames.Select(a =>
            {
                int c;
                countsMap.TryGetValue(a, out c);
                return new { name = a, count = c };
            }).ToList();

            WriteJson(processor, 200, "OK", new { total = filtered.Count, offset = offset, items = page }, "Cache-Control: private, max-age=60");
        }

        private void HandleSequences(HttpProcessor processor, NameValueCollection query)
        {
            string filter = (query["filter"] ?? string.Empty).Trim();
            int limit = Clamp(ParseInt(query["limit"], 200), 1, 500);
            int offset = Math.Max(0, ParseInt(query["offset"], 0));

            int total;
            var pageItems = Library.GetSequencesPage(filter, offset, limit, out total);
            var page = pageItems.Select(s => new { name = s.Name, count = s.BookCount }).ToList();
            WriteJson(processor, 200, "OK", new { total = total, offset = offset, items = page }, "Cache-Control: private, max-age=60");
        }

        private void HandleGenres(HttpProcessor processor, NameValueCollection query)
        {
            string filter = (query["filter"] ?? string.Empty).Trim();
            bool isRu = string.Equals(Localizer.Language, "ru", StringComparison.OrdinalIgnoreCase);
            var genresWithBooks = Library.GetGenresWithBooks() ?? new List<(Genre genre, int bookCount)>();

            // Группируем жанры с одинаковым отображаемым названием (напр. sf_history + sf_history_avant),
            // объединяя теги через запятую и суммируя счётчики.
            var merged = new Dictionary<string, (string Label, List<string> Tags, int Count, string PrimaryTag)>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in genresWithBooks)
            {
                var g = entry.genre;
                int count = entry.bookCount;
                if (g == null || count <= 0) continue;
                string label = isRu && !string.IsNullOrWhiteSpace(g.Translation) ? g.Translation : g.Name;
                if (!string.IsNullOrEmpty(filter) &&
                    label.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    g.Tag.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                string key = GenreAliases.NormalizeDisplayLabel(label);
                if (string.IsNullOrEmpty(key)) key = g.Tag.ToLowerInvariant();

                if (merged.TryGetValue(key, out var existing))
                {
                    if (!existing.Tags.Contains(g.Tag, StringComparer.OrdinalIgnoreCase))
                        existing.Tags.Add(g.Tag);
                    existing.Count += count;
                    merged[key] = existing;
                }
                else
                {
                    merged[key] = (label, new List<string> { g.Tag }, count, g.Tag);
                }
            }

            var list = merged.Values
                .OrderBy(v => v.Label, StringComparer.CurrentCultureIgnoreCase)
                .Select(v => (object)new { tag = string.Join(",", v.Tags), name = v.Label, group = "", count = v.Count })
                .ToList();

            WriteJson(processor, 200, "OK", new { total = list.Count, items = list }, "Cache-Control: private, max-age=60");
        }

        private void HandleBooks(HttpProcessor processor, NameValueCollection query)
        {
            string author = (query["author"] ?? string.Empty).Trim();
            string sequence = (query["sequence"] ?? string.Empty).Trim();
            string genre = (query["genre"] ?? string.Empty).Trim();
            string search = (query["q"] ?? string.Empty).Trim();
            bool includeUploaded = string.Equals(query["includeUploaded"], "1", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(query["includeUploaded"], "true", StringComparison.OrdinalIgnoreCase);
            string sort = (query["sort"] ?? "title").Trim().ToLowerInvariant();
            bool desc = string.Equals(query["dir"], "desc", StringComparison.OrdinalIgnoreCase);
            int limit = Clamp(ParseInt(query["limit"], 100), 1, 200);
            int offset = Math.Max(0, ParseInt(query["offset"], 0));

            UserRecord user = GetAuthenticatedUser(processor);
            Dictionary<string, UserShelfEntry> shelfMap = user != null
                ? UserService.Repository.GetShelf(user.Id, null).ToDictionary(s => s.BookId, s => s, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, UserShelfEntry>(StringComparer.OrdinalIgnoreCase);

            List<Book> books;
            int total;

            if (!string.IsNullOrEmpty(author))
            {
                books = Library.GetBooksByAuthor(author) ?? new List<Book>();
                total = books.Count;
            }
            else if (!string.IsNullOrEmpty(sequence))
            {
                books = Library.GetBooksBySequence(sequence) ?? new List<Book>();
                total = books.Count;
            }
            else if (!string.IsNullOrEmpty(genre))
            {
                if (genre.IndexOf(',') >= 0)
                {
                    var tags = genre.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    books = new List<Book>();
                    foreach (var gt in tags)
                    {
                        foreach (var b in Library.GetBooksByGenre(gt, true) ?? new List<Book>())
                        {
                            if (seen.Add(b.ID)) books.Add(b);
                        }
                    }
                }
                else
                {
                    books = Library.GetBooksByGenre(genre, true) ?? new List<Book>();
                }
                total = books.Count;
            }
            else if (!string.IsNullOrEmpty(search))
            {
                books = Library.GetBooksByTitle(search, true) ?? new List<Book>();
                var byAuthors = Library.GetAuthorsByName(search, true);
                if (byAuthors != null && byAuthors.Count > 0 && byAuthors.Count <= 5)
                {
                    var seen = new HashSet<string>(books.Select(b => b.ID), StringComparer.OrdinalIgnoreCase);
                    foreach (var a in byAuthors)
                    {
                        foreach (var b in Library.GetBooksByAuthor(a) ?? new List<Book>())
                        {
                            if (seen.Add(b.ID)) books.Add(b);
                        }
                    }
                }
                total = books.Count;
            }
            else if (sort == "title" && !desc)
            {
                int page = offset / limit;
                var paged = Library.GetNewBooksPaginated(false, page, limit);
                books = paged != null && paged.Books != null ? paged.Books : new List<Book>();
                total = paged != null ? paged.TotalBooks : books.Count;

                var itemsAlpha = books.Select(b => ToBookRow(b, sequence, shelfMap, null)).ToList();
                if (includeUploaded && user != null)
                    AppendPendingUploads(itemsAlpha, user.Id, search);

                WriteJson(processor, 200, "OK", new { total = total, offset = offset, items = itemsAlpha });
                return;
            }
            else
            {
                int page = offset / limit;
                var paged = Library.GetNewBooksPaginated(sort == "added", page, limit);
                books = paged != null && paged.Books != null ? paged.Books : new List<Book>();
                total = paged != null ? paged.TotalBooks : books.Count;
                var itemsFast = books.Select(b => ToBookRow(b, sequence, shelfMap, null)).ToList();
                if (includeUploaded && user != null)
                    AppendPendingUploads(itemsFast, user.Id, search);
                WriteJson(processor, 200, "OK", new { total = total, offset = offset, items = itemsFast });
                return;
            }

            books = SortBooks(books, sequence, sort, desc);
            var rows = books.Skip(offset).Take(limit).Select(b => ToBookRow(b, sequence, shelfMap, null)).ToList();
            if (includeUploaded && user != null)
                AppendPendingUploads(rows, user.Id, search);

            WriteJson(processor, 200, "OK", new { total = total, offset = offset, items = rows });
        }

        private void AppendPendingUploads(List<object> rows, long userId, string search)
        {
            var uploads = UserService.Repository.GetUploadsByUser(userId);
            foreach (var u in uploads)
            {
                if (u.Status == "ready" && !string.IsNullOrEmpty(u.BookId)) continue;
                if (!string.IsNullOrEmpty(search) && u.OriginalFileName.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                rows.Insert(0, new
                {
                    id = "upload:" + u.Id,
                    title = Path.GetFileNameWithoutExtension(u.OriginalFileName),
                    authors = new string[0],
                    sequence = "",
                    seqNum = (uint)0,
                    size = u.FileSize,
                    added = new DateTime(u.CreatedAtTicks, DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy"),
                    genre = "",
                    format = u.Format,
                    uploadStatus = u.Status,
                    isUploadedPending = true,
                    shelf = new { reading = false, favorite = false, toDownload = false }
                });
            }
        }

        private void HandleBookDetails(HttpProcessor processor, string id)
        {
            Book book = Library.GetBook(id);
            if (book == null)
            {
                WriteJson(processor, 404, "Not Found", new { error = "Book not found." });
                return;
            }
            UserRecord user = GetAuthenticatedUser(processor);
            UserShelfEntry shelf = user != null ? UserService.Repository.GetShelfEntry(user.Id, book.ID) : null;
            bool isRu = string.Equals(Localizer.Language, "ru", StringComparison.OrdinalIgnoreCase);

            var genreNames = (book.Genres ?? new List<string>()).Select(tag =>
            {
                Genre g = Library.GetGenreByTag(tag);
                return g != null ? new { tag = g.Tag, name = isRu && !string.IsNullOrEmpty(g.Translation) ? g.Translation : g.Name } : new { tag = tag, name = tag };
            }).ToList();

            WriteJson(processor, 200, "OK", new
            {
                id = book.ID,
                title = book.Title,
                authors = book.Authors ?? new List<string>(),
                genres = genreNames,
                sequences = (book.Sequences ?? new List<BookSequenceInfo>()).Select(s => new { name = s.Name, number = s.NumberInSequence }).ToList(),
                annotation = book.Annotation ?? string.Empty,
                size = book.DocumentSize,
                format = book.BookType == BookType.FB2 ? "fb2" : "epub",
                added = book.AddedDate > DateTime.MinValue ? book.AddedDate.ToString("dd.MM.yyyy") : "",
                language = book.Language ?? "",
                coverUrl = "/thumbnail/" + Uri.EscapeDataString(book.ID) + ".jpeg",
                readUrl = "/reader/" + Uri.EscapeDataString(book.ID),
                downloadFb2Url = book.BookType == BookType.FB2 ? "/download/" + Uri.EscapeDataString(book.ID) + "/fb2" : null,
                downloadEpubUrl = "/download/" + Uri.EscapeDataString(book.ID) + "/epub",
                shelf = new
                {
                    reading = shelf != null && shelf.IsReading,
                    favorite = shelf != null && shelf.IsFavorite,
                    toDownload = shelf != null && shelf.IsToDownload
                }
            });
        }

        private void HandleAuthMe(HttpProcessor processor)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            WriteJson(processor, 200, "OK", new { user = ToUserDto(user) });
        }

        private void HandleRegister(HttpProcessor processor, JObject json)
        {
            string email = Str(json, "email");
            string password = Str(json, "password");
            string displayName = Str(json, "displayName");
            string ua = processor.HttpHeaders.ContainsKey("User-Agent") ? processor.HttpHeaders["User-Agent"] : "";
            string baseUrl = BuildBaseUrl(processor);

            AuthResult res = UserService.Register(email, password, displayName, processor.RealClientIP, ua, baseUrl);
            if (!res.Success)
            {
                WriteJson(processor, res.StatusCode, StatusText(res.StatusCode), new { error = res.Error });
                return;
            }
            string cookie = BuildSessionCookie(processor, res.SessionToken, false);
            WriteJson(processor, 200, "OK", new
            {
                user = ToUserDto(res.User),
                verificationEmailSent = res.VerificationEmailSent
            }, cookie);
        }

        private void HandleLogin(HttpProcessor processor, JObject json)
        {
            string email = Str(json, "email");
            string password = Str(json, "password");
            string ua = processor.HttpHeaders.ContainsKey("User-Agent") ? processor.HttpHeaders["User-Agent"] : "";

            AuthResult res = UserService.Login(email, password, processor.RealClientIP, ua);
            if (!res.Success)
            {
                WriteJson(processor, res.StatusCode, StatusText(res.StatusCode), new { error = res.Error });
                return;
            }
            string cookie = BuildSessionCookie(processor, res.SessionToken, false);
            WriteJson(processor, 200, "OK", new { user = ToUserDto(res.User) }, cookie);
        }

        private void HandleLogout(HttpProcessor processor)
        {
            string token = processor.GetCookie(UserService.SessionCookieName);
            UserService.Logout(token);
            string cookie = BuildSessionCookie(processor, "", true);
            WriteJson(processor, 200, "OK", new { ok = true }, cookie);
        }

        private void HandleVerifyEmail(HttpProcessor processor, string token)
        {
            bool ok = UserService.VerifyEmailToken(token);
            string html = ok
                ? "<!DOCTYPE html><html lang='ru'><meta charset='utf-8'><body style='font-family:sans-serif;padding:40px'><h2>Email подтверждён!</h2><p><a href='/'>Перейти в FatCatOPDS</a></p></body></html>"
                : "<!DOCTYPE html><html lang='ru'><meta charset='utf-8'><body style='font-family:sans-serif;padding:40px'><h2>Ссылка недействительна или устарела</h2><p><a href='/'>Вернуться в FatCatOPDS</a></p></body></html>";
            processor.WriteCustomResponse(ok ? "200 OK" : "400 Bad Request", "text/html; charset=utf-8", html);
        }

        private void HandleForgot(HttpProcessor processor, JObject json)
        {
            string email = Str(json, "email");
            string err;
            if (!UserService.RequestPasswordReset(email, processor.RealClientIP, BuildBaseUrl(processor), out err))
            {
                WriteJson(processor, 503, "Service Unavailable", new { error = err });
                return;
            }
            WriteJson(processor, 200, "OK", new { ok = true, message = "If an account exists, a reset email has been sent." });
        }

        private void HandleReset(HttpProcessor processor, JObject json)
        {
            string token = Str(json, "token");
            string newPassword = Str(json, "password");
            AuthResult res = UserService.ResetPassword(token, newPassword);
            if (!res.Success)
            {
                WriteJson(processor, res.StatusCode, StatusText(res.StatusCode), new { error = res.Error });
                return;
            }
            WriteJson(processor, 200, "OK", new { ok = true });
        }

        private void HandleGetShelf(HttpProcessor processor, string tag)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            if (user == null)
            {
                WriteJson(processor, 401, "Unauthorized", new { error = "Authorization required." });
                return;
            }
            if (string.Equals(tag, "uploads", StringComparison.OrdinalIgnoreCase))
            {
                HandleMyUploads(processor);
                return;
            }

            var entries = UserService.Repository.GetShelf(user.Id, tag);
            var items = new List<object>();
            var shelfMap = new Dictionary<string, UserShelfEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                Book b = Library.GetBook(e.BookId);
                if (b == null) continue;
                shelfMap[e.BookId] = e;
                items.Add(ToBookRow(b, "", shelfMap, null));
            }
            WriteJson(processor, 200, "OK", new { total = items.Count, items = items });
        }

        private void HandleToggleShelf(HttpProcessor processor, JObject json)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            if (user == null)
            {
                WriteJson(processor, 401, "Unauthorized", new { error = "Authorization required." });
                return;
            }
            string bookId = Str(json, "bookId");
            if (string.IsNullOrWhiteSpace(bookId) || Library.GetBook(bookId) == null)
            {
                WriteJson(processor, 404, "Not Found", new { error = "Book not found." });
                return;
            }
            var cur = UserService.Repository.GetShelfEntry(user.Id, bookId);
            bool reading = json["reading"] != null ? json.Value<bool>("reading") : (cur != null && cur.IsReading);
            bool favorite = json["favorite"] != null ? json.Value<bool>("favorite") : (cur != null && cur.IsFavorite);
            bool toDownload = json["toDownload"] != null ? json.Value<bool>("toDownload") : (cur != null && cur.IsToDownload);

            UserService.Repository.SetShelfFlags(user.Id, bookId, reading, favorite, toDownload);
            WriteJson(processor, 200, "OK", new { bookId = bookId, reading = reading, favorite = favorite, toDownload = toDownload });
        }

        private void HandleGetBookState(HttpProcessor processor, string bookId)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            if (user == null)
            {
                WriteJson(processor, 401, "Unauthorized", new { error = "Authorization required." });
                return;
            }
            var state = UserService.Repository.GetBookState(user.Id, bookId);
            if (state == null)
            {
                WriteJson(processor, 200, "OK", new { found = false });
                return;
            }
            WriteJson(processor, 200, "OK", new
            {
                found = true,
                encryptedPayload = state.EncryptedPayload,
                iv = state.Iv,
                updatedAt = new DateTime(state.UpdatedAtTicks, DateTimeKind.Utc).ToString("o")
            });
        }

        private void HandleSaveBookState(HttpProcessor processor, string bookId, JObject json)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            if (user == null)
            {
                WriteJson(processor, 401, "Unauthorized", new { error = "Authorization required." });
                return;
            }
            string payload = Str(json, "encryptedPayload");
            string iv = Str(json, "iv");
            if (string.IsNullOrEmpty(payload) || string.IsNullOrEmpty(iv) || payload.Length > 65536)
            {
                WriteJson(processor, 400, "Bad Request", new { error = "Invalid encrypted state payload." });
                return;
            }
            UserService.Repository.SaveBookState(user.Id, bookId, payload, iv);
            WriteJson(processor, 200, "OK", new { ok = true });
        }

        private void HandleUpload(HttpProcessor processor, Stream bodyStream)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            if (user == null)
            {
                WriteJson(processor, 401, "Unauthorized", new { error = "Authorization required." });
                return;
            }
            string contentType = processor.HttpHeaders.ContainsKey("Content-Type") ? processor.HttpHeaders["Content-Type"] : "";
            string fileName, tempPath, parseErr;
            if (!UploadHandler.ParseMultipartFile(bodyStream, contentType, out fileName, out tempPath, out parseErr))
            {
                WriteJson(processor, 400, "Bad Request", new { error = parseErr });
                return;
            }
            try
            {
                UploadOutcome outcome = UploadHandler.ProcessUploadedFile(user, fileName, tempPath);
                if (!outcome.Success)
                    WriteJson(processor, outcome.StatusCode, StatusText(outcome.StatusCode), new { error = outcome.Error });
                else
                    WriteJson(processor, 200, "OK", new
                    {
                        uploadId = outcome.UploadId,
                        bookId = outcome.BookId,
                        status = outcome.Status,
                        title = outcome.Title,
                        format = outcome.Format,
                        message = outcome.Message
                    });
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }

        private void HandleMyUploads(HttpProcessor processor)
        {
            UserRecord user = GetAuthenticatedUser(processor);
            if (user == null)
            {
                WriteJson(processor, 401, "Unauthorized", new { error = "Authorization required." });
                return;
            }
            var uploads = UserService.Repository.GetUploadsByUser(user.Id);
            var items = uploads.Select(u => new
            {
                id = u.BookId ?? ("upload:" + u.Id),
                uploadId = u.Id,
                bookId = u.BookId,
                title = u.OriginalFileName,
                authors = new string[0],
                sequence = "",
                seqNum = (uint)0,
                size = u.FileSize,
                added = new DateTime(u.CreatedAtTicks, DateTimeKind.Utc).ToLocalTime().ToString("dd.MM.yyyy"),
                genre = "",
                format = u.Format,
                uploadStatus = u.Status,
                isUploadedPending = u.Status != "ready",
                shelf = new { reading = false, favorite = false, toDownload = false }
            }).ToList();
            WriteJson(processor, 200, "OK", new { total = items.Count, items = items });
        }

        private void HandleHelp(HttpProcessor processor)
        {
            string externalHelp = Path.Combine(Utils.ServiceFilesLocation, "help.html");
            string rulesHtml = File.Exists(externalHelp) ? File.ReadAllText(externalHelp, Encoding.UTF8) : null;
            WriteJson(processor, 200, "OK", new
            {
                appName = "FatCatOPDS",
                version = "1.1.0.1",
                author = "@Rid_Streenger",
                copyright = "Copyright © 2026 Rid Streenger (rid@streenger.net)",
                customRulesHtml = rulesHtml,
                credits = new object[]
                {
                    new { name = "TinyOPDS", author = "SeNSSoFT (sensboston)", url = "https://github.com/sensboston/tinyopds", role = "Base OPDS/HTTP server & catalog engine (MIT)" },
                    new { name = "Certes", author = "fszlin & contributors", url = "https://github.com/fszlin/certes", role = "HTTPS ACME v2 Let's Encrypt client (MIT)" },
                    new { name = "BouncyCastle.Crypto", author = "Legion of the Bouncy Castle Inc.", url = "https://github.com/bcgit/bc-csharp", role = "TLS/ACME cryptography (MIT X11)" },
                    new { name = "Newtonsoft.Json", author = "James Newton-King", url = "https://github.com/JamesNK/Newtonsoft.Json", role = "JSON serialization (MIT)" },
                    new { name = "Caddy (optional external)", author = "Matthew Holt / Caddy contributors", url = "https://github.com/caddyserver/caddy", role = "Optional external reverse proxy (Apache 2.0)" }
                }
            });
        }

        private static UserRecord GetAuthenticatedUser(HttpProcessor processor)
        {
            string token = processor.GetCookie(UserService.SessionCookieName);
            return UserService.GetCurrentUser(token);
        }

        private static object ToUserDto(UserRecord u)
        {
            if (u == null) return null;
            return new { id = u.Id, email = u.Email, displayName = u.DisplayName, kdfSalt = u.KdfSalt, emailVerified = u.EmailVerified };
        }

        private static object ToBookRow(Book b, string activeSequence, Dictionary<string, UserShelfEntry> shelfMap, string uploadStatus)
        {
            string seqName = "";
            uint seqNum = 0;
            if (b.Sequences != null && b.Sequences.Count > 0)
            {
                var match = !string.IsNullOrEmpty(activeSequence)
                    ? b.Sequences.FirstOrDefault(s => string.Equals(s.Name, activeSequence, StringComparison.OrdinalIgnoreCase)) ?? b.Sequences[0]
                    : b.Sequences[0];
                seqName = match.Name;
                seqNum = match.NumberInSequence;
            }
            bool isRu = string.Equals(Localizer.Language, "ru", StringComparison.OrdinalIgnoreCase);
            string genreLabel = "";
            if (b.Genres != null && b.Genres.Count > 0)
            {
                var g = Library.GetGenreByTag(b.Genres[0]);
                genreLabel = g != null ? (isRu && !string.IsNullOrEmpty(g.Translation) ? g.Translation : g.Name) : b.Genres[0];
            }
            UserShelfEntry se = null;
            shelfMap?.TryGetValue(b.ID, out se);

            return new
            {
                id = b.ID,
                title = b.Title ?? "",
                authors = b.Authors ?? new List<string>(),
                sequence = seqName,
                seqNum = seqNum,
                size = b.DocumentSize,
                added = b.AddedDate > DateTime.MinValue ? b.AddedDate.ToString("dd.MM.yyyy") : "",
                genre = genreLabel,
                format = b.BookType == BookType.FB2 ? "fb2" : "epub",
                uploadStatus = uploadStatus ?? "",
                isUploadedPending = false,
                shelf = new
                {
                    reading = se != null && se.IsReading,
                    favorite = se != null && se.IsFavorite,
                    toDownload = se != null && se.IsToDownload
                }
            };
        }

        private static List<Book> SortBooks(List<Book> books, string seq, string sort, bool desc)
        {
            IEnumerable<Book> q;
            switch (sort)
            {
                case "size": q = desc ? books.OrderByDescending(b => b.DocumentSize) : books.OrderBy(b => b.DocumentSize); break;
                case "added": q = desc ? books.OrderByDescending(b => b.AddedDate) : books.OrderBy(b => b.AddedDate); break;
                case "seq":
                    Func<Book, uint> getNum = b =>
                    {
                        if (b.Sequences == null || b.Sequences.Count == 0) return 0;
                        var m = !string.IsNullOrEmpty(seq)
                            ? b.Sequences.FirstOrDefault(s => string.Equals(s.Name, seq, StringComparison.OrdinalIgnoreCase)) ?? b.Sequences[0]
                            : b.Sequences[0];
                        return m.NumberInSequence;
                    };
                    q = desc ? books.OrderByDescending(getNum).ThenBy(b => b.Title) : books.OrderBy(getNum).ThenBy(b => b.Title);
                    break;
                default:
                    q = desc ? books.OrderByDescending(b => b.Title ?? "", StringComparer.OrdinalIgnoreCase)
                             : books.OrderBy(b => b.Title ?? "", StringComparer.OrdinalIgnoreCase);
                    break;
            }
            return q.ToList();
        }

        private static string BuildSessionCookie(HttpProcessor p, string token, bool expire)
        {
            bool secure = p.IsHttps || (p.HttpHeaders.ContainsKey("X-Forwarded-Proto") &&
                string.Equals(p.HttpHeaders["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase));
            string flags = secure ? "; Secure" : "";
            int maxAge = expire ? 0 : (30 * 24 * 3600);
            return string.Format("Set-Cookie: {0}={1}; HttpOnly; SameSite=Lax; Path=/; Max-Age={2}{3}",
                UserService.SessionCookieName, token ?? "", maxAge, flags);
        }

        private static string BuildBaseUrl(HttpProcessor p)
        {
            bool secure = p.IsHttps || (p.HttpHeaders.ContainsKey("X-Forwarded-Proto") &&
                string.Equals(p.HttpHeaders["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase));
            string host = p.HttpHeaders.ContainsKey("Host") ? p.HttpHeaders["Host"] : "localhost";
            return (secure ? "https://" : "http://") + host;
        }

        private static NameValueCollection ParseUrl(string rawUrl, out string path)
        {
            int q = rawUrl.IndexOf('?');
            path = q >= 0 ? rawUrl.Substring(0, q) : rawUrl;
            var col = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
            if (q >= 0 && q + 1 < rawUrl.Length)
            {
                foreach (var pair in rawUrl.Substring(q + 1).Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq >= 0) col[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                    else col[Uri.UnescapeDataString(pair)] = "";
                }
            }
            return col;
        }

        private static JObject ParseJsonBody(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return new JObject();
            try { return JObject.Parse(body); } catch { return new JObject(); }
        }

        private static string Str(JObject o, string key) { return o != null && o[key] != null ? o.Value<string>(key) ?? "" : ""; }
        private static int ParseInt(string s, int fallback) { int v; return int.TryParse(s, out v) ? v : fallback; }
        private static int Clamp(int v, int min, int max) { return v < min ? min : (v > max ? max : v); }
        private static string StatusText(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 409: return "Conflict";
                case 413: return "Payload Too Large";
                case 429: return "Too Many Requests";
                case 503: return "Service Unavailable";
                default: return "Error";
            }
        }

        private static void WriteJson(HttpProcessor p, int code, string text, object data, string extraHeader = null)
        {
            string json = JsonConvert.SerializeObject(data);
            p.WriteCustomResponse(code + " " + text, "application/json; charset=utf-8", json, extraHeader);
        }
    }
}
