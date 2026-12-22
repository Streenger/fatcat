/*
 * This file is part of FatCatOPDS server project (based on TinyOPDS)
 * Copyright (c) 2026 Rid Streenger (rid@streenger.net)
 * SPDX-License-Identifier: MIT
 */

using System;

namespace TinyOPDS.Data
{
    public sealed class UserRecord
    {
        public long Id { get; set; }
        public string Email { get; set; }
        public string DisplayName { get; set; }
        public string PasswordHash { get; set; }
        public string PasswordSalt { get; set; }
        public string KdfSalt { get; set; }
        public bool EmailVerified { get; set; }
        public long CreatedAtTicks { get; set; }
        public long? LastLoginAtTicks { get; set; }
    }

    public sealed class UserSessionRecord
    {
        public string TokenHash { get; set; }
        public long UserId { get; set; }
        public string IpAddress { get; set; }
        public string UserAgent { get; set; }
        public long CreatedAtTicks { get; set; }
        public long ExpiresAtTicks { get; set; }
    }

    public sealed class UserShelfEntry
    {
        public long UserId { get; set; }
        public string BookId { get; set; }
        public bool IsReading { get; set; }
        public bool IsFavorite { get; set; }
        public bool IsToDownload { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    public sealed class UserBookStateEntry
    {
        public long UserId { get; set; }
        public string BookId { get; set; }
        public string EncryptedPayload { get; set; }
        public string Iv { get; set; }
        public long UpdatedAtTicks { get; set; }
    }

    public sealed class UserUploadRecord
    {
        public long Id { get; set; }
        public long UserId { get; set; }
        public string BookId { get; set; }
        public string OriginalFileName { get; set; }
        public string StoredPath { get; set; }
        public string Format { get; set; }
        public long FileSize { get; set; }
        public string ContentHash { get; set; }
        public string Status { get; set; } // ready | pending | rejected
        public long CreatedAtTicks { get; set; }
        public long? ProcessedAtTicks { get; set; }
    }
}
