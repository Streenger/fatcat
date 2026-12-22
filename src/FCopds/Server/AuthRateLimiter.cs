/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;
using System.Collections.Generic;

namespace TinyOPDS.Server
{
    /// <summary>
    /// Sliding-window IP rate limiter for authentication endpoints.
    /// Bans an IP after MaxFailuresPerWindow failed attempts inside WindowDuration.
    /// </summary>
    public static class AuthRateLimiter
    {
        public static int MaxFailuresPerWindow { get; set; } = 100;
        public static TimeSpan WindowDuration { get; set; } = TimeSpan.FromHours(1);
        public static TimeSpan BanDuration { get; set; } = TimeSpan.FromHours(1);

        public static int MaxEmailSendsPerWindow { get; set; } = 10;

        private sealed class IpEntry
        {
            public readonly Queue<DateTime> Failures = new Queue<DateTime>();
            public readonly Queue<DateTime> EmailSends = new Queue<DateTime>();
            public DateTime BannedUntilUtc = DateTime.MinValue;
            public DateTime LastLoggedUtc = DateTime.MinValue;
        }

        private static readonly object SyncRoot = new object();
        private static readonly Dictionary<string, IpEntry> Entries =
            new Dictionary<string, IpEntry>(StringComparer.OrdinalIgnoreCase);

        public static bool IsBanned(string ip, out TimeSpan retryAfter)
        {
            retryAfter = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(ip))
                return false;

            DateTime now = DateTime.UtcNow;
            lock (SyncRoot)
            {
                IpEntry entry;
                if (!Entries.TryGetValue(ip, out entry))
                    return false;

                if (entry.BannedUntilUtc > now)
                {
                    retryAfter = entry.BannedUntilUtc - now;
                    return true;
                }

                if (entry.BannedUntilUtc != DateTime.MinValue)
                    entry.BannedUntilUtc = DateTime.MinValue;

                PruneQueue(entry.Failures, now - WindowDuration);
                return false;
            }
        }

        public static bool RecordFailure(string ip, out bool newlyBanned)
        {
            newlyBanned = false;
            if (string.IsNullOrWhiteSpace(ip))
                return false;

            DateTime now = DateTime.UtcNow;
            lock (SyncRoot)
            {
                IpEntry entry = GetOrCreate(ip);
                PruneQueue(entry.Failures, now - WindowDuration);
                entry.Failures.Enqueue(now);

                if (entry.Failures.Count >= MaxFailuresPerWindow)
                {
                    if (entry.BannedUntilUtc <= now)
                        newlyBanned = true;
                    entry.BannedUntilUtc = now + BanDuration;
                    return true;
                }

                return false;
            }
        }

        public static void RecordSuccess(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return;

            lock (SyncRoot)
            {
                IpEntry entry;
                if (Entries.TryGetValue(ip, out entry))
                {
                    entry.Failures.Clear();
                    if (entry.BannedUntilUtc <= DateTime.UtcNow)
                        entry.BannedUntilUtc = DateTime.MinValue;
                }
            }
        }

        public static bool TryAllowEmailSend(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return false;

            DateTime now = DateTime.UtcNow;
            lock (SyncRoot)
            {
                IpEntry entry = GetOrCreate(ip);
                PruneQueue(entry.EmailSends, now - WindowDuration);
                if (entry.EmailSends.Count >= MaxEmailSendsPerWindow)
                    return false;

                entry.EmailSends.Enqueue(now);
                return true;
            }
        }

        public static bool ShouldLogBan(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return false;

            DateTime now = DateTime.UtcNow;
            lock (SyncRoot)
            {
                IpEntry entry = GetOrCreate(ip);
                if ((now - entry.LastLoggedUtc).TotalSeconds < 30)
                    return false;
                entry.LastLoggedUtc = now;
                return true;
            }
        }

        public static int BannedCount
        {
            get
            {
                DateTime now = DateTime.UtcNow;
                int count = 0;
                lock (SyncRoot)
                {
                    foreach (var kv in Entries)
                    {
                        if (kv.Value.BannedUntilUtc > now)
                            count++;
                    }
                }
                return count;
            }
        }

        public static void ClearAll()
        {
            lock (SyncRoot)
            {
                Entries.Clear();
            }
        }

        private static IpEntry GetOrCreate(string ip)
        {
            IpEntry entry;
            if (!Entries.TryGetValue(ip, out entry))
            {
                entry = new IpEntry();
                Entries[ip] = entry;
            }
            return entry;
        }

        private static void PruneQueue(Queue<DateTime> queue, DateTime cutoff)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();
        }
    }
}
