// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Runtime.CompilerServices;
using System.Text;

namespace Mail2Pst.Core;

/// <summary>.NET knows only a few charsets until this is done. Without it the mail parser reads windows-1252 and all
/// Asian text as Latin-1 and says nothing, so it must happen before any mail is read, whatever runs first.</summary>
internal static class CodePages
{
#pragma warning disable CA2255 // Nothing else runs before every entry point of the library.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        Encoding.RegisterProvider(Text.WebEncodings.Instance);       // the first one that knows a set is used
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }
}
