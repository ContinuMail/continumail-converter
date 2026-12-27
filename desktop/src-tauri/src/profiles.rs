// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

//! Finds the Thunderbird profiles of this computer.

use serde::Serialize;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ProfileEntry {
    name: String,
    path: String,
    is_default: bool,
    accounts: Vec<String>,
    convertible: bool,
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
                raw.clone()
            };
            let norm = raw.replace('\\', "/");
            let is_default = if installed { defaults.contains(&norm) } else { sd.is_some() };
            ProfileEntry { name, path: abs, is_default, accounts: Vec::new(), convertible: false }
        })
        .collect()
}

/// Parse mail.identity.*.useremail values from prefs.js. Pure. Case-insensitive dedupe, keep first.
fn parse_identity_emails(prefs: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    let mut seen: std::collections::HashSet<String> = std::collections::HashSet::new();
    for line in prefs.lines() {
        let l = line.trim_start();
        if !l.starts_with("user_pref(") { continue; }
        let Some((key_raw, val_raw)) = two_quoted(l) else { continue; };
        if !(key_raw.starts_with("mail.identity.") && key_raw.ends_with(".useremail")) { continue; }
        let mid = &key_raw["mail.identity.".len()..key_raw.len() - ".useremail".len()];
        if mid.is_empty() || mid.contains('.') { continue; }
        let Some(v) = prefs_unescape(&val_raw) else { continue; };
        let v = v.trim().to_string();
        if v.is_empty() { continue; }
        if seen.insert(v.to_lowercase()) { out.push(v); }
    }
    out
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

fn is_convertible(email_count: usize, has_mail_store: bool) -> bool { email_count > 0 || has_mail_store }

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

#[tauri::command]
pub(crate) fn list_thunderbird_profiles() -> Result<Vec<ProfileEntry>, String> {
    let appdata = match std::env::var_os("APPDATA") {
        Some(v) => std::path::PathBuf::from(v),
        None => return Ok(vec![]),
    };
    let tb = appdata.join("Thunderbird");
    let ini = tb.join("profiles.ini");
    let content = match std::fs::read_to_string(&ini) {
        Ok(c) => c,
        Err(_) => return Ok(vec![]),
    };
    let mut out = Vec::new();
    for e in parse_profiles_ini(&content, &tb) {
        let dir = std::path::Path::new(&e.path);
        let accounts = std::fs::read_to_string(dir.join("prefs.js"))
            .map(|p| parse_identity_emails(&p))
            .unwrap_or_default();
        let convertible = is_convertible(accounts.len(), has_mail_store(dir));
        out.push(ProfileEntry { name: e.name, path: e.path, is_default: e.is_default, accounts, convertible });
    }
    Ok(out)
}

/// Returns %APPDATA%\Thunderbird\Profiles when it exists, else None. Windows-only app.
#[tauri::command]
pub(crate) fn default_thunderbird_profiles_dir() -> Result<Option<String>, String> {
    let appdata = match std::env::var_os("APPDATA") {
        Some(v) => std::path::PathBuf::from(v),
        None => return Ok(None),
    };
    let dir = appdata.join("Thunderbird").join("Profiles");
    Ok(if dir.is_dir() { Some(dir.to_string_lossy().to_string()) } else { None })
}

#[cfg(test)]
mod profile_scan_tests {
    use super::*;
    use std::fs;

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
    fn parse_emails_unescapes_and_skips_malformed() {
        let p = "\
user_pref(\"mail.identity.id1.useremail\", \"al\\u00e6ce@example.com\");\n\
user_pref(\"mail.identity.id2.useremail\", \"bad\\xZZ@example.com\");\n\
user_pref(\"mail.identity.id3.useremail\", \"   \");\n";
        assert_eq!(parse_identity_emails(p), vec!["alæce@example.com"]); // id2 skipped (bad escape), id3 empty
    }

    #[test]
    fn convertible_truth_table() {
        assert!(is_convertible(1, false));
        assert!(is_convertible(0, true));
        assert!(!is_convertible(0, false));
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
