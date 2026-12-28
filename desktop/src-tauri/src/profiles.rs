// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

//! Finds the Thunderbird profiles of this computer.

use serde::Serialize;
use std::path::{Path, PathBuf};

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ProfileEntry {
    name: String,
    path: String,
    is_default: bool,
    accounts: Vec<String>,
    convertible: bool,
    /// Size of the files with mail in the profile. None when there are too many files to count.
    mail_bytes: Option<u64>,
    /// Whether the settings name a place outside the profile. Its mail is not in the size.
    mail_elsewhere: bool,
    /// When Thunderbird last wrote to the profile, in milliseconds since 1970.
    last_used: Option<u64>,
}

/// Parse profiles.ini. `tb_root` = the Thunderbird dir (parent of Profiles/). Pure + testable.
fn parse_profiles_ini(content: &str, tb_root: &std::path::Path) -> Vec<ProfileEntry> {
    let mut defaults: Vec<String> = Vec::new();
    let mut profiles: Vec<(String, String, bool, Option<String>)> = Vec::new();
    let mut sec = String::new();
    let (mut name, mut path, mut is_rel, mut sec_default) =
        (None::<String>, None::<String>, true, None::<String>);

    for line in content.lines() {
        let l = line.trim();
        if l.starts_with('[') && l.ends_with(']') {
            if sec.starts_with("Profile") {
                if let (Some(n), Some(p)) = (name.take(), path.take()) {
                    profiles.push((n, p, is_rel, sec_default.take()));
                }
            }
            sec = l[1..l.len() - 1].to_string();
            name = None;
            path = None;
            is_rel = true;
            sec_default = None;
            continue;
        }
        let Some((k, v)) = l.split_once('=') else {
            continue;
        };
        let (k, v) = (k.trim(), v.trim());
        if sec.starts_with("Install") && k == "Default" {
            defaults.push(v.replace('\\', "/"));
        } else if sec.starts_with("Profile") {
            match k {
                "Name" => name = Some(v.to_string()),
                "Path" => path = Some(v.to_string()),
                "IsRelative" => is_rel = v == "1",
                "Default" if v == "1" => sec_default = Some("1".into()),
                _ => {}
            }
        }
    }
    if sec.starts_with("Profile") {
        if let (Some(n), Some(p)) = (name.take(), path.take()) {
            profiles.push((n, p, is_rel, sec_default.take()));
        }
    }

    // Thunderbird starts with the profile of its installation. "Default=1" is from older versions and can be at another one.
    let installed = profiles.iter().any(|(_, raw, _, _)| defaults.contains(&raw.replace('\\', "/")));
    profiles
        .into_iter()
        .map(|(name, raw, is_rel, sd)| {
            let abs = if is_rel {
                tb_root.join(&raw).to_string_lossy().to_string()
            } else {
                real_place(&raw, tb_root)
            };
            let norm = raw.replace('\\', "/");
            let is_default = if installed { defaults.contains(&norm) } else { sd.is_some() };
            ProfileEntry { name, path: abs, is_default, accounts: Vec::new(), convertible: false, mail_bytes: None, mail_elsewhere: false, last_used: None }
        })
        .collect()
}

/// The version from the Microsoft Store believes that its private folder is AppData, and can write a path in that way.
fn real_place(path: &str, tb_root: &Path) -> String {
    let own = tb_root.parent().filter(|r| r.parent().is_some_and(|c| c.ends_with("LocalCache")));
    let data = own.and_then(|r| r.ancestors().find(|a| a.ends_with("Packages"))).and_then(|p| p.parent()).and_then(|l| l.parent());
    if let (Some(own), Some(data)) = (own, data) {
        let seen = data.join("Roaming").to_string_lossy().replace('/', "\\").to_lowercase() + "\\";
        let plain = path.replace('/', "\\");
        if plain.to_lowercase().starts_with(&seen) {
            if let Some(rest) = plain.get(seen.len()..) {
                let place = own.join(rest);
                if place.is_dir() { return place.to_string_lossy().to_string(); }
            }
        }
    }
    path.to_string()
}

/// The addresses of the accounts that Thunderbird shows, from prefs.js. Without a list of accounts, all addresses. Pure. Case-insensitive dedupe, keep first.
fn parse_identity_emails(prefs: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    let mut seen: std::collections::HashSet<String> = std::collections::HashSet::new();
    let shown = shown_identities(prefs);
    for line in prefs.lines() {
        let l = line.trim_start();
        if !l.starts_with("user_pref(") { continue; }
        let Some((key_raw, val_raw)) = two_quoted(l) else { continue; };
        if !(key_raw.starts_with("mail.identity.") && key_raw.ends_with(".useremail")) { continue; }
        let mid = &key_raw["mail.identity.".len()..key_raw.len() - ".useremail".len()];
        if mid.is_empty() || mid.contains('.') || shown.as_ref().is_some_and(|s| !s.contains(mid)) { continue; }
        let Some(v) = prefs_unescape(&val_raw) else { continue; };
        let v = v.trim().to_string();
        if v.is_empty() { continue; }
        if seen.insert(v.to_lowercase()) { out.push(v); }
    }
    out
}

/// The identities of the listed accounts, or None without a list. PrefsAccountReader has the same rules for the mail itself.
fn shown_identities(prefs: &str) -> Option<std::collections::HashSet<String>> {
    let mut values = std::collections::HashMap::new();
    let mut took_them_over = false;
    for line in prefs.lines().map(str::trim_start).filter(|l| l.starts_with("user_pref(")) {
        if let Some((key, value)) = two_quoted(line) { values.insert(key, value); }
        if let Some(rest) = line.strip_prefix("user_pref(\"mailnews.append_preconfig_accounts.version\",") {
            took_them_over = rest.trim().trim_end_matches([')', ';', ' ']).parse::<i32>().is_ok_and(|v| v > 1);
        }
    }
    let added = values.get("mail.accountmanager.appendaccounts").filter(|_| !took_them_over);
    let listed = values.get("mail.accountmanager.accounts");
    if listed.is_none() && added.is_none() { return None; }
    let names = |s: &str| s.split(',').map(|n| n.trim().to_string()).filter(|n| !n.is_empty()).collect::<Vec<_>>();
    Some([listed, added].into_iter().flatten().flat_map(|l| names(l))
        .filter_map(|a| values.get(&format!("mail.account.{a}.identities"))).flat_map(|i| names(i)).collect())
}

/// Raw contents (escapes intact) of the first two double-quoted strings on a line, or None.
fn two_quoted(s: &str) -> Option<(String, String)> {
    let chars: Vec<char> = s.chars().collect();
    let mut found: Vec<String> = Vec::new();
    let mut i = 0;
    while i < chars.len() && found.len() < 2 {
        if chars[i] != '"' { i += 1; continue; }
        i += 1;
        let mut buf = String::new();
        loop {
            if i >= chars.len() { return None; }
            let c = chars[i];
            if c == '\\' {
                if i + 1 >= chars.len() { return None; }
                buf.push(c); buf.push(chars[i + 1]); i += 2; continue;
            }
            if c == '"' { i += 1; break; }
            buf.push(c); i += 1;
        }
        found.push(buf);
    }
    if found.len() == 2 { Some((found.remove(0), found.remove(0))) } else { None }
}

/// Unescape a prefs.js double-quoted value. None on dangling/unknown escape.
fn prefs_unescape(raw: &str) -> Option<String> {
    let mut s = String::with_capacity(raw.len());
    let mut it = raw.chars().peekable();
    while let Some(ch) = it.next() {
        if ch != '\\' { s.push(ch); continue; }
        match it.next()? {
            '\\' => s.push('\\'), '"' => s.push('"'),
            'n' => s.push('\n'), 'r' => s.push('\r'), 't' => s.push('\t'),
            'u' => {
                let hex: String = (0..4).map(|_| it.next()).collect::<Option<String>>()?;
                let cp = u32::from_str_radix(&hex, 16).ok()?;
                s.push(char::from_u32(cp)?);
            }
            _ => return None,
        }
    }
    Some(s)
}

/// Mail in another place counts too, because only the next page can look there.
fn is_convertible(email_count: usize, has_mail_store: bool, mail_elsewhere: bool) -> bool { email_count > 0 || has_mail_store || mail_elsewhere }

/// True if Mail/, ImapMail/ or News/ contains, at any depth, a file or a link. An index counts too: it is a folder whose mail
/// file is missing, and the next page says so. Links are not followed, because one can lead back to where it is.
fn has_mail_store(profile_dir: &std::path::Path) -> bool {
    ["Mail", "ImapMail", "News"].iter().any(|s| dir_has_mailbox_file(&profile_dir.join(s)))
}

fn dir_has_mailbox_file(dir: &std::path::Path) -> bool {
    let Ok(rd) = std::fs::read_dir(dir) else { return false; };
    for entry in rd.flatten() {
        match entry.file_type() {
            Ok(kind) if kind.is_dir() => if dir_has_mailbox_file(&entry.path()) { return true; },
            _ => return true,
        }
    }
    false
}

/// The folders where Thunderbird can keep its profiles: the usual one, and that of each package from the Microsoft Store.
/// Windows gives a program from the Store a folder of its own in place of AppData\\Roaming.
fn thunderbird_roots(roaming: Option<&Path>, local: Option<&Path>) -> Vec<PathBuf> {
    let mut roots: Vec<PathBuf> = roaming.map(|r| r.join("Thunderbird")).into_iter().collect();
    let packages = local.map(|l| l.join("Packages")).and_then(|p| std::fs::read_dir(p).ok());
    let mut store: Vec<PathBuf> = packages.into_iter().flatten().flatten()
        .filter(|e| e.file_name().to_string_lossy().to_lowercase().contains("thunderbird"))
        .map(|e| e.path().join("LocalCache").join("Roaming").join("Thunderbird"))
        .collect();
    store.sort();
    roots.extend(store);
    roots.into_iter().filter(|r| r.is_dir()).collect()
}

/// The profiles of one folder: those in profiles.ini, and those that only lie there, such as after a new installation.
fn profiles_in(root: &Path) -> Vec<ProfileEntry> {
    // The file can have a mark at its start, or a name in an old encoding. Neither may hide all profiles.
    let ini = std::fs::read(root.join("profiles.ini")).unwrap_or_default();
    let mut found = parse_profiles_ini(String::from_utf8_lossy(&ini).trim_start_matches('\u{feff}'), root);
    let mut others: Vec<PathBuf> = std::fs::read_dir(root.join("Profiles")).into_iter().flatten().flatten().map(|e| e.path())
        .filter(|p| p.join("prefs.js").is_file() || has_mail_store(p))
        .filter(|p| !found.iter().any(|f| same_path(Path::new(&f.path), p)))
        .collect();
    others.sort();
    for p in others {
        let name = p.file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_default();
        found.push(ProfileEntry { name, path: p.to_string_lossy().to_string(), is_default: false, accounts: Vec::new(), convertible: false, mail_bytes: None, mail_elsewhere: false, last_used: None });
    }
    found.into_iter().map(describe).collect()
}

fn same_path(a: &Path, b: &Path) -> bool {
    let plain = |p: &Path| p.to_string_lossy().replace('/', "\\").trim_end_matches('\\').to_lowercase();
    plain(a) == plain(b)
}

fn describe(e: ProfileEntry) -> ProfileEntry {
    let dir = Path::new(&e.path);
    let prefs = std::fs::read(dir.join("prefs.js")).map(|p| String::from_utf8_lossy(&p).to_string()).unwrap_or_default();
    let accounts = parse_identity_emails(&prefs);
    let mail_elsewhere = prefs.lines().any(|l| l.contains("\"mail.server.") && l.contains(".directory-rel\"") && (l.contains("\"[ProfD]../") || !l.contains("\"[ProfD]")));
    let convertible = is_convertible(accounts.len(), has_mail_store(dir), mail_elsewhere);
    let mail_bytes = mail_bytes(dir, MOST_FILES);
    let last_used = ["prefs.js", "session.json", "global-messages-db.sqlite", "parent.lock"].iter()
        .filter_map(|f| std::fs::metadata(dir.join(f)).and_then(|m| m.modified()).ok())
        .filter_map(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|d| d.as_millis() as u64).max();
    ProfileEntry { accounts, convertible, mail_bytes, mail_elsewhere, last_used, ..e }
}

const MOST_FILES: usize = 200_000;

/// Size of the mail in the profile, without the indexes. Links are not followed.
fn mail_bytes(profile: &Path, most: usize) -> Option<u64> {
    let mut open: Vec<PathBuf> = ["Mail", "ImapMail", "News"].iter().map(|s| profile.join(s)).collect();
    let (mut total, mut seen) = (0u64, 0usize);
    while let Some(dir) = open.pop() {
        for entry in std::fs::read_dir(dir).into_iter().flatten().flatten() {
            seen += 1;
            if seen > most { return None; }
            let Ok(kind) = entry.file_type() else { continue; };
            let name = entry.file_name().to_string_lossy().to_lowercase();
            // Copies for the search of Windows are not read as mail.
            if kind.is_dir() { if !name.ends_with(".mozmsgs") { open.push(entry.path()); } continue; }
            if !kind.is_file() || [".msf", ".dat", ".sqlite", ".html", ".json", ".rdf"].iter().any(|e| name.ends_with(e)) { continue; }
            total += entry.metadata().map(|m| m.len()).unwrap_or(0);
        }
    }
    Some(total)
}

fn env_path(name: &str) -> Option<PathBuf> { std::env::var_os(name).map(PathBuf::from) }

/// List the Thunderbird profiles on this computer. Resolves to an empty list when there are none.
#[tauri::command(async)]
pub(crate) fn list_thunderbird_profiles() -> Result<Vec<ProfileEntry>, String> {
    Ok(thunderbird_roots(env_path("APPDATA").as_deref(), env_path("LOCALAPPDATA").as_deref()).iter().flat_map(|r| profiles_in(r)).collect())
}

/// What the list shows about profiles that were found in a folder the user chose.
#[tauri::command(async)]
pub(crate) fn describe_profiles(paths: Vec<String>) -> Vec<ProfileEntry> {
    paths.into_iter().map(|path| {
        let name = Path::new(&path).file_name().map(|n| n.to_string_lossy().to_string()).unwrap_or_else(|| path.clone());
        describe(ProfileEntry { name, path, is_default: false, accounts: Vec::new(), convertible: false, mail_bytes: None, mail_elsewhere: false, last_used: None })
    }).collect()
}

/// The folder where the file picker starts, or None.
#[tauri::command]
pub(crate) fn default_thunderbird_profiles_dir() -> Result<Option<String>, String> {
    let dir = thunderbird_roots(env_path("APPDATA").as_deref(), env_path("LOCALAPPDATA").as_deref()).into_iter()
        .map(|r| r.join("Profiles")).find(|d| d.is_dir());
    Ok(dir.map(|d| d.to_string_lossy().to_string()))
}

#[cfg(test)]
mod profile_scan_tests {
    use super::*;
    use std::fs;

    fn write(file: PathBuf, text: &[u8]) {
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(file, text).unwrap();
    }

    #[test]
    fn finds_the_profiles_of_every_installation() {
        let root = std::env::temp_dir().join(format!("cm-roots-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        let (roaming, local) = (root.join("Roaming"), root.join("Local"));
        let store = local.join("Packages/MozillaThunderbird.MZLA_h5892qc0xkpca/LocalCache/Roaming/Thunderbird");
        // An old profile in the usual place, and the one in use in the folder of the Store.
        write(roaming.join("Thunderbird/profiles.ini"), b"[Profile0]\nName=default\nIsRelative=1\nPath=Profiles/old.default\nDefault=1\n");
        write(roaming.join("Thunderbird/Profiles/old.default/Mail/Local Folders/Inbox"), b"");
        // A mark at the start, and a name that is not UTF-8.
        write(store.join("profiles.ini"), b"\xEF\xBB\xBF[Install1]\nDefault=Profiles/new.default\n[Profile0]\nName=J\xF8rgen\nIsRelative=1\nPath=Profiles/new.default\n");
        write(store.join("Profiles/new.default/ImapMail/a/INBOX"), &[b'x'; 5000]);
        write(store.join("Profiles/new.default/ImapMail/a/INBOX.msf"), &[b'x'; 900]);
        write(store.join("Profiles/new.default/ImapMail/a/INBOX.mozmsgs/1.wdseml"), &[b'x'; 700]);
        write(store.join("Profiles/new.default/prefs.js"), b"user_pref(\"x\", \"\xE9\");\nuser_pref(\"mail.server.server1.directory-rel\", \"[ProfD]../../../../../../../Post/a\");\nuser_pref(\"mail.identity.id1.useremail\", \"a@example.com\");\n");
        // One that profiles.ini does not know any more, and an empty folder that Thunderbird makes.
        write(store.join("Profiles/lost.default/Mail/Local Folders/Work"), b"1234");
        fs::create_dir_all(store.join("Profiles/xyz.default")).unwrap();
        // One whose only mail is in another place, without an address.
        write(store.join("Profiles/only.default/prefs.js"), b"user_pref(\"mail.server.server1.directory-rel\", \"[ProfD]../../../X\");\n");
        fs::create_dir_all(local.join("Packages/Other.App_1")).unwrap();

        let roots = thunderbird_roots(Some(&roaming), Some(&local));
        assert_eq!(roots, [roaming.join("Thunderbird"), store.clone()]);
        let all: Vec<ProfileEntry> = roots.iter().flat_map(|r| profiles_in(r)).collect();
        let shown: Vec<_> = all.iter().map(|p| (Path::new(&p.path).file_name().unwrap().to_str().unwrap(), p.is_default, p.convertible, p.mail_bytes)).collect();
        assert_eq!(shown, [("old.default", true, true, Some(0)), ("new.default", true, true, Some(5000)), ("lost.default", false, true, Some(4)), ("only.default", false, true, Some(0))]);
        assert_eq!(all[1].accounts, ["a@example.com"]);
        assert!(all[1].mail_elsewhere && !all[0].mail_elsewhere);
        assert!(all[1].last_used.is_some() && all[0].last_used.is_none());
        assert_eq!(mail_bytes(&store.join("Profiles/new.default"), 1), None);
        // A path that the version from the Store wrote as it sees it.
        let seen = roaming.join("Thunderbird").join("Profiles").join("lost.default");
        write(store.join("profiles.ini"), format!("[Profile0]\nName=x\nIsRelative=0\nPath={}\n", seen.display()).as_bytes());
        assert!(profiles_in(&store).iter().any(|p| p.name == "x" && p.mail_bytes == Some(4)));
        assert!(thunderbird_roots(Some(&root.join("none")), None).is_empty());
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn parse_emails_dedupes_case_insensitively_keeping_first() {
        let p = "\
user_pref(\"mail.identity.id1.useremail\", \"Alice@EXAMPLE.com\");\n\
user_pref(\"mail.identity.id2.useremail\", \"alice@example.com\");\n\
user_pref(\"mail.identity.id3.useremail\", \"bob@example.test\");\n\
user_pref(\"mail.identity.id4.fullName\", \"Not An Email\");\n";
        assert_eq!(parse_identity_emails(p), vec!["Alice@EXAMPLE.com", "bob@example.test"]);
    }

    #[test]
    fn emails_of_removed_accounts_are_not_named() {
        let p = "\
user_pref(\"mail.identity.id1.useremail\", \"a@example.com\");\n\
user_pref(\"mail.identity.id2.useremail\", \"b@example.com\");\n\
user_pref(\"mail.identity.id3.useremail\", \"old@example.com\");\n\
user_pref(\"mail.identity.id4.useremail\", \"added@example.com\");\n\
user_pref(\"mail.account.account1.identities\", \"id1, id2\");\n\
user_pref(\"mail.account.account3.identities\", \"id3\");\n\
user_pref(\"mail.account.account4.identities\", \"id4\");\n";
        let all = ["a@example.com", "b@example.com", "old@example.com", "added@example.com"];
        assert_eq!(parse_identity_emails(p), all);
        let listed = format!("{p}user_pref(\"mail.accountmanager.accounts\", \"account1\");\n");
        assert_eq!(parse_identity_emails(&listed), all[..2]);
        let added = format!("{listed}user_pref(\"mail.accountmanager.appendaccounts\", \"account4\");\n");
        assert_eq!(parse_identity_emails(&added), [all[0], all[1], all[3]]);
        let done = format!("{added}user_pref(\"mailnews.append_preconfig_accounts.version\", 2);\n");
        assert_eq!(parse_identity_emails(&done), all[..2]);
    }

    #[test]
    fn parse_emails_unescapes_and_skips_malformed() {
        let p = "\
user_pref(\"mail.identity.id1.useremail\", \"al\\u00e6ce@example.com\");\n\
user_pref(\"mail.identity.id2.useremail\", \"bad\\xZZ@example.com\");\n\
user_pref(\"mail.identity.id3.useremail\", \"   \");\n";
        assert_eq!(parse_identity_emails(p), vec!["alæce@example.com"]); // id2 skipped (bad escape), id3 empty
    }

    #[test]
    fn convertible_truth_table() {
        assert!(is_convertible(1, false, false));
        assert!(is_convertible(0, true, false));
        assert!(is_convertible(0, false, true));
        assert!(!is_convertible(0, false, false));
    }

    #[test]
    fn mail_store_detection() {
        let root = std::env::temp_dir().join(format!("cm-mailstore-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        let a = root.join("a"); fs::create_dir_all(a.join("Mail/Local Folders")).unwrap();
        fs::write(a.join("Mail/Local Folders/Inbox"), b"x").unwrap();
        assert!(has_mail_store(&a));
        let b = root.join("b"); fs::create_dir_all(b.join("Mail/Local Folders")).unwrap();
        fs::write(b.join("Mail/Local Folders/Inbox.msf"), b"x").unwrap();
        assert!(has_mail_store(&b), "a folder without its mail file is a folder all the same");
        let c = root.join("c"); fs::create_dir_all(c.join("Mail/Local Folders/Archives.sbd")).unwrap();
        fs::write(c.join("Mail/Local Folders/Archives.sbd/2024"), b"x").unwrap();
        assert!(has_mail_store(&c));
        let d = root.join("d"); fs::create_dir_all(d.join("ImapMail/acct")).unwrap();
        fs::write(d.join("ImapMail/acct/INBOX"), b"x").unwrap();
        assert!(has_mail_store(&d));
        let e = root.join("e"); fs::create_dir_all(e.join("Mail")).unwrap(); fs::create_dir_all(e.join("ImapMail")).unwrap();
        assert!(!has_mail_store(&e));
        let _ = fs::remove_dir_all(&root);
    }

    #[cfg(windows)]
    #[test]
    fn mail_store_detection_does_not_follow_links() {
        let root = std::env::temp_dir().join(format!("cm-maillink-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        fs::create_dir_all(root.join("p/Mail")).unwrap();
        fs::create_dir_all(root.join("away")).unwrap();
        fs::write(root.join("away/Inbox"), b"x").unwrap();
        // A link is enough to show the profile, whose page then says where it leads. Following one can never end.
        for (link, target) in [("loop", root.join("p/Mail")), ("out", root.join("away"))] {
            let made = std::process::Command::new("cmd").args(["/c", "mklink", "/J"])
                .arg(root.join("p").join("Mail").join(link).to_string_lossy().replace('/', "\\"))
                .arg(target.to_string_lossy().replace('/', "\\")).output().unwrap();
            assert!(made.status.success());
        }
        assert!(has_mail_store(&root.join("p")));
        for link in ["out", "loop"] { fs::remove_dir(root.join("p/Mail").join(link)).unwrap(); }
        fs::remove_dir_all(&root).unwrap();
    }
}

#[cfg(test)]
mod profiles_ini_tests {
    use super::*;
    use std::path::Path;

    const INI: &str = "\
[Install4F96D1932A9F858E]\n\
Default=Profiles/abc.default-release\n\
\n\
[Profile0]\n\
Name=default-release\n\
IsRelative=1\n\
Path=Profiles/abc.default-release\n\
\n\
[Profile1]\n\
Name=dev\n\
IsRelative=1\n\
Path=Profiles/xyz.dev\n";

    #[test]
    fn parses_profiles_and_marks_default() {
        let out = parse_profiles_ini(INI, Path::new("C:/TB"));
        assert_eq!(out.len(), 2);
        let def = out.iter().find(|p| p.is_default).unwrap();
        assert_eq!(def.name, "default-release");
        assert!(def.path.ends_with("Profiles/abc.default-release") || def.path.ends_with("Profiles\\abc.default-release"));
        assert!(!out.iter().find(|p| p.name == "dev").unwrap().is_default);
    }

    // Thunderbird itself uses the profile of its installation. The older mark can stand at another one.
    #[test]
    fn the_default_of_the_installation_wins() {
        let out = parse_profiles_ini(&INI.replace("Path=Profiles/xyz.dev", "Path=Profiles/xyz.dev\nDefault=1"), Path::new("C:/TB"));
        let names: Vec<_> = out.iter().filter(|p| p.is_default).map(|p| p.name.as_str()).collect();
        assert_eq!(names, ["default-release"]);
        let old = parse_profiles_ini("[Profile0]\nName=a\nIsRelative=1\nPath=a\n[Profile1]\nName=b\nIsRelative=1\nPath=b\nDefault=1\n", Path::new("C:/TB"));
        assert_eq!(old.iter().filter(|p| p.is_default).map(|p| p.name.as_str()).collect::<Vec<_>>(), ["b"]);
    }

    #[test]
    fn empty_content_yields_empty() {
        assert!(parse_profiles_ini("", Path::new("C:/x")).is_empty());
    }
}
