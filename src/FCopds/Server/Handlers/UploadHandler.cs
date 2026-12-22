/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using TinyOPDS.Data;
using TinyOPDS.Parsers;

namespace TinyOPDS.Server
{
    public sealed class UploadOutcome
    {
        public bool Success { get; set; }
        public int StatusCode { get; set; } = 200;
        public string Error { get; set; }
        public long UploadId { get; set; }
        public string BookId { get; set; }
        public string Status { get; set; } // ready | pending
        public string Title { get; set; }
        public string Format { get; set; }
        public string Message { get; set; }
    }

    public static class UploadHandler
    {
        private static readonly HashSet<string> AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".fb2", ".zip", ".epub", ".mobi", ".azw3", ".pdf", ".djvu", ".doc", ".docx", ".rtf", ".txt"
        };

        public static string UploadsRootPath
        {
            get
            {
                string custom = Properties.Settings.Default.UploadsPath;
                if (!string.IsNullOrWhiteSpace(custom))
                    return custom.Trim();
                return Path.Combine(Utils.ServiceFilesLocation, "uploads");
            }
        }

        public static string ReadyDirectory { get { return Path.Combine(UploadsRootPath, "ready"); } }
        public static string PendingDirectory { get { return Path.Combine(UploadsRootPath, "pending"); } }

        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(ReadyDirectory);
            Directory.CreateDirectory(PendingDirectory);
        }

        public static UploadOutcome ProcessUploadedFile(UserRecord user, string originalFileName, string tempFilePath)
        {
            if (user == null)
                return Fail(401, "Authorization required.");
            if (string.IsNullOrWhiteSpace(originalFileName) || string.IsNullOrWhiteSpace(tempFilePath) || !File.Exists(tempFilePath))
                return Fail(400, "No file uploaded.");

            EnsureDirectories();

            string safeName = SanitizeFileName(Path.GetFileName(originalFileName));
            if (string.IsNullOrWhiteSpace(safeName))
                return Fail(400, "Invalid file name.");

            string lower = safeName.ToLowerInvariant();
            bool isFb2Zip = lower.EndsWith(".fb2.zip");
            string ext = isFb2Zip ? ".fb2.zip" : Path.GetExtension(lower);

            if (!AllowedExtensions.Contains(isFb2Zip ? ".zip" : ext))
                return Fail(400, "Unsupported file format. Allowed: fb2, fb2.zip, epub, mobi, azw3, pdf, djvu, doc, docx, rtf, txt.");

            long fileSize = new FileInfo(tempFilePath).Length;
            long maxBytes = Math.Max(1L, Properties.Settings.Default.MaxUploadSizeMB > 0 ? Properties.Settings.Default.MaxUploadSizeMB : 50) * 1024L * 1024L;
            if (fileSize <= 0)
                return Fail(400, "Uploaded file is empty.");
            if (fileSize > maxBytes)
                return Fail(413, "File exceeds maximum allowed upload size.");

            string sha256 = ComputeSha256(tempFilePath);
            if (UserService.Repository.ExistsUploadByHash(sha256))
                return Fail(409, "This exact file has already been uploaded.");

            bool treatAsReadyFb2 = ext == ".fb2" || isFb2Zip;
            if (!treatAsReadyFb2 && ext == ".zip")
            {
                if (ZipContainsSingleFb2(tempFilePath))
                    treatAsReadyFb2 = true;
            }

            string targetDir = treatAsReadyFb2 ? ReadyDirectory : PendingDirectory;
            string uniquePrefix = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_") + Guid.NewGuid().ToString("N").Substring(0, 8) + "_";
            string storedPath = Path.Combine(targetDir, uniquePrefix + safeName);
            File.Move(tempFilePath, storedPath);

            if (treatAsReadyFb2)
            {
                try
                {
                    Book parsed = ParseUploadedFb2(storedPath, ext == ".fb2");
                    if (parsed != null)
                    {
                        parsed.DocumentSize = (uint)Math.Min(fileSize, uint.MaxValue);
                        parsed.AddedDate = DateTime.Now;
                        if (string.IsNullOrEmpty(parsed.ID))
                            parsed.ID = Guid.NewGuid().ToString("B").ToUpperInvariant();
                        Library.Add(parsed);

                        long id = UserService.Repository.AddUpload(new UserUploadRecord
                        {
                            UserId = user.Id,
                            BookId = parsed.ID,
                            OriginalFileName = safeName,
                            StoredPath = storedPath,
                            Format = isFb2Zip ? "fb2.zip" : (ext == ".zip" ? "fb2.zip" : "fb2"),
                            FileSize = fileSize,
                            ContentHash = sha256,
                            Status = "ready",
                            CreatedAtTicks = DateTime.UtcNow.Ticks
                        });

                        return new UploadOutcome
                        {
                            Success = true,
                            StatusCode = 200,
                            UploadId = id,
                            BookId = parsed.ID,
                            Status = "ready",
                            Title = parsed.Title,
                            Format = "fb2",
                            Message = "Book uploaded and added to the library."
                        };
                    }
                }
                catch (Exception ex)
                {
                    Log.WriteLine(LogLevel.Warning, "Uploaded FB2 parse failed ({0}), moving to pending: {1}", safeName, ex.Message);
                }

                // Fallback to pending if FB2 parse failed
                string pendingFallback = Path.Combine(PendingDirectory, uniquePrefix + safeName);
                try { File.Move(storedPath, pendingFallback); storedPath = pendingFallback; } catch { }
            }

            long pendingId = UserService.Repository.AddUpload(new UserUploadRecord
            {
                UserId = user.Id,
                BookId = null,
                OriginalFileName = safeName,
                StoredPath = storedPath,
                Format = ext.TrimStart('.'),
                FileSize = fileSize,
                ContentHash = sha256,
                Status = "pending",
                CreatedAtTicks = DateTime.UtcNow.Ticks
            });

            return new UploadOutcome
            {
                Success = true,
                StatusCode = 200,
                UploadId = pendingId,
                BookId = null,
                Status = "pending",
                Title = Path.GetFileNameWithoutExtension(safeName),
                Format = ext.TrimStart('.'),
                Message = "File uploaded and queued for administrator processing (conversion / OCR)."
            };
        }

        private static Book ParseUploadedFb2(string path, bool rawFb2)
        {
            var parser = new FB2Parser();
            if (rawFb2)
            {
                using (var fs = File.OpenRead(path))
                    return parser.Parse(fs, path);
            }

            using (var zip = ZipFile.OpenRead(path))
            {
                var entry = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".fb2", StringComparison.OrdinalIgnoreCase));
                if (entry == null) return null;
                if (entry.Length > 100L * 1024L * 1024L) return null; // zip-bomb guard

                using (var s = entry.Open())
                {
                    return parser.Parse(s, path);
                }
            }
        }

        private static bool ZipContainsSingleFb2(string zipPath)
        {
            try
            {
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var fb2s = zip.Entries.Where(e => e.Name.EndsWith(".fb2", StringComparison.OrdinalIgnoreCase)).ToList();
                    return fb2s.Count == 1 && fb2s[0].Length <= 100L * 1024L * 1024L;
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool ParseMultipartFile(Stream bodyStream, string contentType, out string fileName, out string tempFilePath, out string error)
        {
            fileName = null;
            tempFilePath = null;
            error = null;

            string boundary = ExtractBoundary(contentType);
            if (string.IsNullOrEmpty(boundary))
            {
                error = "Missing multipart boundary.";
                return false;
            }

            byte[] data;
            using (var ms = new MemoryStream())
            {
                bodyStream.CopyTo(ms);
                data = ms.ToArray();
            }

            byte[] boundaryBytes = Encoding.ASCII.GetBytes("--" + boundary);
            int idx = IndexOf(data, boundaryBytes, 0);
            while (idx >= 0)
            {
                int partStart = idx + boundaryBytes.Length;
                if (partStart + 2 <= data.Length && data[partStart] == '-' && data[partStart + 1] == '-')
                    break;
                if (partStart + 2 <= data.Length && data[partStart] == '\r' && data[partStart + 1] == '\n')
                    partStart += 2;
                else if (partStart + 1 <= data.Length && data[partStart] == '\n')
                    partStart += 1;

                int nextBoundary = IndexOf(data, boundaryBytes, partStart);
                if (nextBoundary < 0) break;

                int headerEnd = IndexOf(data, new byte[] { 13, 10, 13, 10 }, partStart);
                int sepLen = 4;
                if (headerEnd < 0 || headerEnd > nextBoundary)
                {
                    headerEnd = IndexOf(data, new byte[] { 10, 10 }, partStart);
                    sepLen = 2;
                }
                if (headerEnd >= 0 && headerEnd < nextBoundary)
                {
                    string headers = Encoding.UTF8.GetString(data, partStart, headerEnd - partStart);
                    int fnIdx = headers.IndexOf("filename=\"", StringComparison.OrdinalIgnoreCase);
                    if (fnIdx >= 0)
                    {
                        int fnStart = fnIdx + 10;
                        int fnEnd = headers.IndexOf('"', fnStart);
                        if (fnEnd > fnStart)
                        {
                            fileName = headers.Substring(fnStart, fnEnd - fnStart);
                            int contentStart = headerEnd + sepLen;
                            int contentEnd = nextBoundary;
                            if (contentEnd >= 2 && data[contentEnd - 2] == '\r' && data[contentEnd - 1] == '\n')
                                contentEnd -= 2;
                            else if (contentEnd >= 1 && data[contentEnd - 1] == '\n')
                                contentEnd -= 1;

                            int len = Math.Max(0, contentEnd - contentStart);
                            tempFilePath = Path.Combine(Path.GetTempPath(), "fatcat_upload_" + Guid.NewGuid().ToString("N") + ".tmp");
                            using (var fs = File.Create(tempFilePath))
                                fs.Write(data, contentStart, len);
                            return true;
                        }
                    }
                }
                idx = nextBoundary;
            }

            error = "No file field found in multipart upload.";
            return false;
        }

        private static string ExtractBoundary(string contentType)
        {
            if (string.IsNullOrEmpty(contentType)) return null;
            int idx = contentType.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            string b = contentType.Substring(idx + 9).Trim();
            int semi = b.IndexOf(';');
            if (semi >= 0) b = b.Substring(0, semi).Trim();
            return b.Trim('"');
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int startIndex)
        {
            int limit = haystack.Length - needle.Length;
            for (int i = startIndex; i <= limit; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
            {
                if (invalid.Contains(ch) || ch == '/' || ch == '\\') sb.Append('_');
                else sb.Append(ch);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length > 180 ? cleaned.Substring(cleaned.Length - 180) : cleaned;
        }

        private static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static UploadOutcome Fail(int code, string msg)
        {
            return new UploadOutcome { Success = false, StatusCode = code, Error = msg };
        }
    }
}
