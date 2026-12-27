// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace Mail2Pst.TestSupport;

/// <summary>Synthetic Thunderbird profiles that show zero messages, or leave a folder out, each for another reason (issue 121).</summary>
public static class FolderStateProfiles
{
    public static readonly string[] Names =
        ["empty-file", "no-file", "moved", "delivers-elsewhere", "same-names", "unsupported", "no-folder"];

    /// <summary>Writes the profile to an empty directory, which it makes, and returns that directory.</summary>
    public static string Write(string name, string root)
    {
        var profile = new Writer(root);
        profile.Account(1, "none", "Mail/Local Folders", "Local Folders");
        profile.Mail("Mail/Local Folders/Inbox", 3);
        switch (name)
        {
            case "empty-file":
                profile.Account(2, "imap", "ImapMail/imap.example.com", "imap.example.com", "alice@example.com");
                profile.Mail("ImapMail/imap.example.com/INBOX", 0, listed: 120);
                profile.Mail("ImapMail/imap.example.com/Drafts", 0, listed: 0);
                break;
            case "no-file":
                profile.Account(2, "imap", "ImapMail/imap.example.com", "imap.example.com", "alice@example.com");
                profile.Mail("ImapMail/imap.example.com/INBOX", 2, listed: 2);
                profile.Index("ImapMail/imap.example.com/Archive", 40);
                profile.Index("ImapMail/imap.example.com/Archive.sbd/2025", 7);
                profile.Index("ImapMail/imap.example.com/Drafts", 0);
                break;
            case "moved":
                profile.Account(2, "pop3", "../elsewhere/pop.example.com", "pop.example.com", "alice@example.com");
                profile.Mail("Mail/pop.example.com/Inbox", 0);
                break;
            case "delivers-elsewhere":
                profile.Account(2, "pop3", "Mail/pop.example.com", "pop.example.com", "alice@example.com");
                profile.Pref("mail.server.server2.deferred_to_account", "account1");
                profile.Mail("Mail/pop.example.com/Inbox", 0);
                break;
            case "same-names":
                profile.Mail("Mail/Local Folders/Inbox.mbox", 2);
                profile.Mail("Mail/Local Folders/Archive.mbox", 1);
                profile.Mail("Mail/Local Folders/Archive.mbox.sbd/2025", 4);
                profile.Mail("Mail/Local Folders/Work", 0);
                profile.Mail("Mail/Local Folders/WORK.sbd/Plans", 5);
                break;
            case "unsupported":
                profile.Mail("Mail/Local Folders/Research.msf", 2);
                profile.Text("Mail/Local Folders/Strange", "This is not how mail begins.\r\n");
                foreach (string part in new[] { "cur/a", "cur/b", "new/c", "tmp/half" }) profile.Text("Mail/Local Folders/Letters/" + part, "Subject: a\r\n\r\nx\r\n");
                break;
            case "no-folder":
                profile.Account(2, "imap", "ImapMail/imap.example.com", "imap.example.com", "alice@example.com");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
        profile.Finish();
        return root;
    }

    /// <summary>A Thunderbird index that lists this many mails. <paramref name="offline"/>: the first of them are marked as stored on this computer.</summary>
    public static string Index(int mails, int offline = 0, string id = "m", bool search = false, bool opened = true, int? flags = null, Func<int, int>? place = null)
    {
        var text = new StringBuilder("// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(81=ns:msg:db:table:kind:msgs)" +
            "(82=ns:msg:db:row:scope:dbfolderinfo:all)(83=ns:msg:db:table:kind:dbfolderinfo)(88=flags)(89=message-id)(8A=numMsgs)(8B=searchStr)(8C=UIDValidity)(8D=storeToken) >\n");
        text.Append($"{{1:^82 {{(k^83:c)(s=9)}} [1(^8A={mails:x})(^88={flags ?? (opened ? 4 : 0x82014):x}){(opened ? "(^8C=7)" : "")}{(search ? "(^8B=AND \\(unread,is,true\\))" : "")}] }}\n");
        if (mails > 0)
        {
            text.Append("{1:^80 {(k^81:c)(s=9)}\n");
            for (int i = 1; i <= mails; i++) text.Append($" [{i:x}(^88={(i <= offline ? 0x81 : 1):x})(^89={id}{i}@example.com){(place is null ? "" : $"(^8D={place(i)})")}]\n");
            text.Append("}\n");
        }
        return text.ToString();
    }

    private sealed class Writer(string root)
    {
        private readonly List<string> _prefs = [];

        public void Pref(string key, string value) => _prefs.Add($"user_pref(\"{key}\", \"{value}\");");

        public void Account(int n, string type, string directory, string host, string? email = null)
        {
            Pref($"mail.server.server{n}.type", type);
            Pref($"mail.server.server{n}.hostname", host);
            Pref($"mail.server.server{n}.name", email ?? host);
            Pref($"mail.server.server{n}.directory-rel", "[ProfD]" + directory);
            Pref($"mail.account.account{n}.server", $"server{n}");
            if (email is null) return;
            Pref($"mail.account.account{n}.identities", $"id{n}");
            Pref($"mail.identity.id{n}.useremail", email);
        }

        public void Text(string file, string text)
        {
            string path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        public void Mail(string file, int count, int? listed = null)
        {
            Text(file, string.Concat(Enumerable.Range(1, count).Select(i =>
                $"From - Tue Dec {i:00} 10:00:00 2026\r\nMessage-ID: <m{i}@example.com>\r\nDate: {i:00} Dec 2026 10:00:00 +0000\r\n" +
                $"From: bo@example.org\r\nTo: alice@example.com\r\nSubject: Mail {i}\r\n\r\nText {i}\r\n\r\n")));
            if (listed is { } mails) Index(file, mails, count);
        }

        public void Index(string file, int mails, int offline = 0) => Text(file + ".msf", FolderStateProfiles.Index(mails, offline));

        public void Finish() => Text("prefs.js", string.Join("\n", _prefs) + "\n");
    }
}
