// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
//! Runs the built `pst-validate --dump` against a PST the converter CLI writes from a synthetic mbox.

use std::{path::Path, process::Command};

#[test]
fn dump_reports_subject_recipient_and_attachment_hash() {
    let Some(cli) = std::env::var_os("MAIL2PST_CLI") else {
        assert!(
            std::env::var("MAIL2PST_FIDELITY_REQUIRED").as_deref() != Ok("1"),
            "MAIL2PST_FIDELITY_REQUIRED=1 but MAIL2PST_CLI is not set"
        );
        eprintln!("skipped: set MAIL2PST_CLI to the built continumail-convert executable");
        return;
    };

    let work = std::env::temp_dir().join(format!("pst-validate-dump-{}", std::process::id()));
    let out = work.join("out");
    std::fs::create_dir_all(&out).unwrap();
    // The first mail gets a tag with a colour. Without one there is no category list to read.
    let fixture =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../fixtures/mbox-with-attachments.mbox");
    let mut mails = std::fs::read(fixture).unwrap();
    let first = mails.iter().position(|b| *b == b'\n').unwrap() + 1;
    mails.splice(first..first, *b"X-Mozilla-Keys: $label1\n");
    let mbox = work.join("tagged.mbox");
    std::fs::write(&mbox, mails).unwrap();
    std::fs::write(
        work.join("prefs.js"),
        "user_pref(\"mailnews.tags.$label1.tag\", \"Work\");\nuser_pref(\"mailnews.tags.$label1.color\", \"#FF0000\");\n",
    )
    .unwrap();
    let config = serde_json::json!({"profilePath": work, "outputs": [{
        "name": "Dump", "maxSizeMB": 100, "folderMapping": "mirror",
        "sources": [{"path": mbox, "type": "mbox"}]
    }]});
    std::fs::write(work.join("config.json"), config.to_string()).unwrap();
    let converted = Command::new(cli)
        .args(["convert", "--config"])
        .arg(work.join("config.json"))
        .arg("--output")
        .arg(&out)
        .output()
        .expect("run the converter CLI");
    assert!(
        converted.status.success(),
        "convert failed: {}",
        String::from_utf8_lossy(&converted.stdout)
    );
    let pst = std::fs::read_dir(&out)
        .unwrap()
        .map(|e| e.unwrap().path())
        .find(|p| p.extension().is_some_and(|e| e == "pst"))
        .expect("a PST was written");

    let dumped = Command::new(env!("CARGO_BIN_EXE_pst-validate"))
        .arg("--dump")
        .arg(&pst)
        .output()
        .unwrap();
    let text = String::from_utf8_lossy(&dumped.stdout);
    assert!(dumped.status.success(), "dump failed: {text}");
    let dump: serde_json::Value = serde_json::from_str(&text).unwrap();
    let raw = Command::new(env!("CARGO_BIN_EXE_pst-validate"))
        .arg("--dump-raw")
        .arg(&pst)
        .output()
        .unwrap();
    let raw: serde_json::Value = serde_json::from_slice(&raw.stdout).unwrap();
    let _ = std::fs::remove_dir_all(&work);

    // Only the raw dump has the file, its folders and the names of the properties.
    for key in ["store", "folders", "searchItems", "names"] {
        assert!(dump.get(key).is_none(), "{key}");
        assert!(raw.get(key).is_some(), "{key}");
    }
    assert_eq!(raw["store"]["0x0FF9"]["size"], 16);
    let folder = raw["messages"][0]["folder"].clone();
    let folders = raw["folders"].as_array().unwrap();
    let own = folders.iter().find(|f| f["path"] == folder).unwrap();
    assert_eq!(own["props"]["0x3602"], 6);
    assert_eq!(own["node"].as_u64().unwrap() & 0x1F, 2); // NID_TYPE_NORMAL_FOLDER
    assert_eq!(raw["messages"][0]["node"].as_u64().unwrap() & 0x1F, 4); // NID_TYPE_NORMAL_MESSAGE
    assert!(raw["searchItems"].as_array().unwrap().is_empty());

    assert_eq!(dump["schemaVersion"], 1);
    let messages = dump["messages"].as_array().unwrap();
    assert_eq!(messages.len(), 6);
    assert!(
        !dump["messages"].to_string().contains("\"error\""),
        "{text}"
    );
    assert_eq!(dump["errors"], serde_json::json!([]), "{text}");
    // The hidden category list has no sub-node tree: read in full, and noted without counting.
    let hidden = dump["associatedMessages"].as_array().unwrap();
    assert_eq!(hidden.len(), 1, "{text}");
    assert_eq!(
        hidden[0]["class"], "IPM.Configuration.CategoryList",
        "{text}"
    );
    assert_eq!(
        hidden[0]["notices"],
        serde_json::json!(["Missing Sub-Node Tree on message"]),
        "{text}"
    );
    assert!(hidden[0].get("error").is_none(), "{text}");
    assert_eq!(
        hidden[0]["props"]["0x001A"], "IPM.Configuration.CategoryList",
        "{text}"
    );
    assert_eq!(dump["unverified"], 0, "{text}");
    let message = messages
        .iter()
        .find(|m| {
            m["props"]["0x0037"]
                .as_str()
                .is_some_and(|s| s.ends_with("Mixed with attachment"))
        })
        .expect("subject 0x0037");
    assert_eq!(message["class"], "IPM.Note");
    assert_eq!(message["recipients"][0]["type"], 1);
    assert_eq!(message["recipients"][0]["address"], "bob@example.com");
    let attachments: Vec<_> = messages
        .iter()
        .flat_map(|m| m["attachments"].as_array().unwrap())
        .collect();
    // An attached mail is an item of its own. Every file has a hash.
    let (mails, files): (Vec<&serde_json::Value>, Vec<&serde_json::Value>) =
        attachments.iter().partition(|a| !a["message"].is_null());
    assert_eq!(mails.len(), 1, "{text}");
    assert_eq!(mails[0]["message"]["props"]["0x0070"], "Inner message");
    assert!(!files.is_empty());
    for attachment in &files {
        assert_eq!(
            attachment["sha256"].as_str().map(str::len),
            Some(64),
            "{attachment}"
        );
    }
    // PidTagHtml alone carries its bytes (encoded outside this tool), so the HTML can be searched.
    let html = messages
        .iter()
        .find_map(|m| {
            m["props"]["0x0037"]
                .as_str()
                .filter(|s| s.ends_with("Alternative no attachment"))
                .map(|_| &m["props"]["0x1013"])
        })
        .expect("the alternative message");
    assert_eq!(
        html["base64"],
        "PGh0bWw+PGJvZHk+PHA+SFRNTCB2ZXJzaW9uLjwvcD48L2JvZHk+PC9odG1sPg=="
    );
    assert_eq!(html["size"], 46);
    assert!(message["attachments"][0]["props"]["0x3701"]
        .get("base64")
        .is_none());
    // "Attachment content here.\n", hashed outside this tool.
    assert_eq!(message["attachments"][0]["size"], 25);
    assert_eq!(
        message["attachments"][0]["sha256"],
        "52165f468c16915f5b4bfc41d591a7d76ab364f260d55653ae3325ce1184809e"
    );
}

#[test]
fn dump_of_a_file_that_cannot_be_opened_fails() {
    let path = std::env::temp_dir().join(format!(
        "pst-validate-dump-garbage-{}.pst",
        std::process::id()
    ));
    std::fs::write(&path, b"this is not a PST file at all").unwrap();
    let dumped = Command::new(env!("CARGO_BIN_EXE_pst-validate"))
        .arg("--dump")
        .arg(&path)
        .output()
        .unwrap();
    let _ = std::fs::remove_file(&path);
    assert!(!dumped.status.success());
    let dump: serde_json::Value = serde_json::from_slice(&dumped.stdout).unwrap();
    assert_eq!(dump["unverified"], 1);
    assert_eq!(dump["errors"][0]["stage"], "open");
}
