// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using System.Text.Json;

namespace Mail2Pst.TestSupport;

/// <summary>A synthetic Thunderbird profile in which some folders are for outgoing mail, each known to Thunderbird in another way.</summary>
public sealed class OutgoingProfile(string root)
{
    public const string Local = "Mail/Local Folders", Pop = "Mail/pop.example.org", Imap = "ImapMail/imap.example.com";
    public const int SentMail = 0x200, Drafts = 0x400, Queue = 0x800, Inbox = 0x1000, Templates = 0x400000, Mailbox = 4;

    /// <summary>How the settings begin the address of a folder of these accounts.</summary>
    public static readonly string OfImap = $"imap://{Uri.EscapeDataString("alice@example.com")}@imap.example.com/", OfPop = $"mailbox://{Uri.EscapeDataString("alice@example.org")}@pop.example.org/";

    private readonly StringBuilder _prefs = new();
    private readonly Dictionary<string, object> _cache = [];

    public string Root => root;
    public string At(string file) => Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));

    public OutgoingProfile Pref(string key, string value)
    {
        _prefs.Append($"user_pref(\"{key}\", {JsonSerializer.Serialize(value)});\n");
        return this;
    }

    public OutgoingProfile Account(int n, string type, string directory, string host, string user)
    {
        Pref($"mail.server.server{n}.type", type).Pref($"mail.server.server{n}.hostname", host).Pref($"mail.server.server{n}.userName", user);
        Pref($"mail.server.server{n}.directory-rel", "[ProfD]" + directory).Pref($"mail.account.account{n}.server", $"server{n}");
        return type == "none" ? this : Pref($"mail.account.account{n}.identities", $"id{n}").Pref($"mail.identity.id{n}.useremail", user);
    }

    public OutgoingProfile Accounts() => Account(1, "none", Local, "Local Folders", "nobody")
        .Account(2, "imap", Imap, "imap.example.com", "alice@example.com").Account(3, "pop3", Pop, "pop.example.org", "alice@example.org");

    /// <param name="flags">Those that the index of the folder has. Without it there is no index.</param>
    /// <param name="cached">Those that Thunderbird's list of folders has.</param>
    public OutgoingProfile Folder(string file, int? flags = null, int? cached = null, int mails = 1, string? name = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(file))!);
        File.WriteAllText(At(file), string.Concat(Enumerable.Range(1, mails).Select(i =>
            $"From - Tue Dec {i:00} 10:00:00 2026\r\nMessage-ID: <{Uri.EscapeDataString(file)}.{i}@example.com>\r\nDate: {i:00} Dec 2026 10:00:00 +0000\r\n" +
            $"From: Alice <alice@example.com>\r\nTo: Bo <bo@example.org>\r\nSubject: Mail {i}\r\n\r\nText {i}\r\n\r\n")));
        if (flags is not null)
        {
            string index = FolderStateProfiles.Index(mails, mails, id: Uri.EscapeDataString(file) + ".", flags: flags);
            if (name is not null) index = index.Replace("(8D=storeToken)", "(8D=storeToken)(8F=folderName)").Replace("(^8C=7)", $"(^8C=7)(^8F={name})");
            File.WriteAllText(At(file) + ".msf", index);
        }
        if (cached is not null) Cache(At(file) + ".msf", cached.Value);
        return this;
    }

    public OutgoingProfile Cache(string path, int flags)
    {
        _cache[path] = new { flags, totalMsgs = 1 };
        return this;
    }

    public OutgoingProfile Finish()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(At("prefs.js"), _prefs.ToString());
        if (_cache.Count > 0) File.WriteAllText(At("folderCache.json"), JsonSerializer.Serialize(_cache));
        return this;
    }
}
