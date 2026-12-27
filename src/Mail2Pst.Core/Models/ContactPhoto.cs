// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;

namespace Mail2Pst.Core.Models;

/// <summary>An embedded contact photo: raw image bytes + its media type (e.g. "image/jpeg").</summary>
public class ContactPhoto
{
    public byte[] Bytes { get; set; } = Array.Empty<byte>();
    public string MediaType { get; set; } = "image/jpeg";

    /// <summary>Outlook shows JPEG, PNG, GIF and BMP. The picture box of a contact stays empty with WebP.</summary>
    public bool ShownByOutlook => Bytes is [0xFF, 0xD8, ..] or [0x89, 0x50, 0x4E, 0x47, ..] or [0x47, 0x49, 0x46, 0x38, ..] or [0x42, 0x4D, ..];
}
