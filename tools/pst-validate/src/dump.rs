// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
//! `--dump`: every message property the independent reader can see, as JSON. The consumer judges
//! the converter with it, so nothing unreadable is dropped: it becomes `{"error": ...}` and is
//! counted in `unverified`.

use crate::{check_contents, message_count_or_error, open_store_at};
use outlook_pst::{
    ltp::{
        prop_context::{GuidValue, PropertyValue},
        table_context::{TableContext, TableRowColumnValue, TableRowData},
    },
    messaging::{
        attachment::{Attachment, AttachmentData, UnicodeAttachment},
        folder::Folder,
        message::{Message, UnicodeMessage},
        named_prop::{NamedPropertyGuid, NamedPropertyId, PS_MAPI, PS_PUBLIC_STRINGS},
        store::{Store, UnicodeStore},
    },
    ndb::node_id::NodeId,
};
use serde_json::{json, Map, Value};
use sha2::{Digest, Sha256};
use std::{
    collections::{HashMap, HashSet},
    panic::{catch_unwind, AssertUnwindSafe},
    rc::Rc,
};

/// Attached messages nest; a corrupt file must not recurse without end.
const MAX_DEPTH: usize = 64;
const ATTACH_DATA: u16 = 0x3701;
const ATTACH_METHOD: u16 = 0x3705;
const MESSAGE_CLASS: u16 = 0x001A;
const HTML: u16 = 0x1013;

pub fn dump(path: &str) -> Value {
    let mut dumper = Dumper::default();
    let opened = match guard(|| open_store_at(path)) {
        Ok(store) => {
            dumper.store(&store);
            true
        }
        Err(e) => {
            dumper.fail("open", e);
            false
        }
    };
    json!({
        "schemaVersion": 1,
        "opened": opened,
        "messages": dumper.messages,
        "associatedMessages": dumper.associated,
        "errors": dumper.errors,
        "unverified": dumper.unverified,
    })
}

/// The crate indexes some corrupt structures directly, so a panic is an unreadable value too.
fn guard<T, E: std::fmt::Display>(read: impl FnOnce() -> Result<T, E>) -> Result<T, String> {
    match catch_unwind(AssertUnwindSafe(read)) {
        Ok(result) => result.map_err(|e| e.to_string()),
        Err(_) => Err("the reader panicked".into()),
    }
}

fn binary(data: &[u8]) -> Value {
    json!({"size": data.len(), "sha256": sha256(data)})
}

/// Standard alphabet with padding (RFC 4648 section 4).
fn base64(data: &[u8]) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let mut group = [0; 3];
        group[..chunk.len()].copy_from_slice(chunk);
        let bits = u32::from_be_bytes([0, group[0], group[1], group[2]]);
        for i in 0..4 {
            out.push(if i <= chunk.len() {
                char::from(ALPHABET[(bits >> (18 - 6 * i)) as usize & 63])
            } else {
                '='
            });
        }
    }
    out
}

fn sha256(data: &[u8]) -> String {
    Sha256::digest(data)
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

fn guid(value: &GuidValue) -> String {
    let d = value.data4();
    format!(
        "{{{:08x}-{:04x}-{:04x}-{:02x}{:02x}-{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}}}",
        value.data1(),
        value.data2(),
        value.data3(),
        d[0],
        d[1],
        d[2],
        d[3],
        d[4],
        d[5],
        d[6],
        d[7]
    )
}

#[derive(Default)]
struct Dumper {
    messages: Vec<Value>,
    associated: Vec<Value>,
    errors: Vec<Value>,
    unverified: u64,
    /// Property ID (0x8000 and up) to `{guid}:name-or-id`.
    names: HashMap<u16, String>,
}

impl Dumper {
    /// The only way an `error` enters the output, so `unverified` counts every one.
    fn error(&mut self, message: impl std::fmt::Display) -> Value {
        self.unverified += 1;
        json!({"error": message.to_string()})
    }

    /// An error that belongs to no single value.
    fn fail(&mut self, stage: &str, message: impl std::fmt::Display) {
        self.unverified += 1;
        self.errors
            .push(json!({"stage": stage, "error": message.to_string()}));
    }

    fn store(&mut self, store: &Rc<UnicodeStore>) {
        if let Err(e) = self.load_names(store) {
            self.fail("named_properties", e);
        }
        let root = guard(|| store.open_folder(&store.properties().ipm_sub_tree_entry_id()?));
        match root {
            Ok(root) => self.folder(store, root.as_ref(), &mut Vec::new(), &mut HashSet::new()),
            Err(e) => self.fail("ipm_subtree", e),
        }
    }

    fn load_names(&mut self, store: &Rc<UnicodeStore>) -> Result<(), String> {
        let map = guard(|| store.named_property_map())?;
        let map = map.properties();
        let guids = guard(|| map.stream_guid())?;
        for entry in guard(|| map.stream_entry())? {
            // Indexed here: the crate's lookup_guid offsets the GUID index by three entries.
            let set = match entry.guid() {
                NamedPropertyGuid::Mapi => Some(&PS_MAPI),
                NamedPropertyGuid::PublicStrings => Some(&PS_PUBLIC_STRINGS),
                NamedPropertyGuid::GuidIndex(index) => guids.get(usize::from(index)),
                NamedPropertyGuid::None => None,
            };
            let name = match entry.id() {
                NamedPropertyId::Number(id) => Ok(format!("0x{id:04X}")),
                NamedPropertyId::StringOffset(offset) => {
                    guard(|| map.lookup_string(offset)).map(|s| s.to_string())
                }
            };
            // An unresolved entry is reported on each value that uses it.
            if let (Some(set), Ok(name)) = (set, name) {
                self.names
                    .insert(entry.prop_id(), format!("{}:{name}", guid(set)));
            }
        }
        Ok(())
    }

    fn folder(
        &mut self,
        store: &Rc<UnicodeStore>,
        folder: &dyn Folder,
        path: &mut Vec<String>,
        seen: &mut HashSet<u32>,
    ) {
        let label = path.join(" / ");
        if !seen.insert(u32::from(folder.properties().node_id())) {
            self.fail("hierarchy_table", format!("{label}: folder appears twice"));
            return;
        }

        // The IPM subtree root holds no items of its own that a mail client counts.
        if !path.is_empty() {
            let (declared, error) =
                message_count_or_error(&label, folder.properties().content_count());
            if let Some(e) = error {
                self.fail(&e.stage, e.message);
            } else if let Err(e) = guard(|| check_contents(folder, declared)) {
                self.fail("contents_table", format!("{label}: {e}"));
            }
        }
        for id in row_ids(folder.contents_table()) {
            let message = self.folder_message(store, folder.contents_table(), id, path);
            self.messages.push(message);
        }
        for id in row_ids(folder.associated_table()) {
            let message = self.folder_message(store, folder.associated_table(), id, path);
            self.associated.push(message);
        }

        let children = row_ids(folder.hierarchy_table());
        // The crate reports an unreadable hierarchy table as no table at all.
        if folder.hierarchy_table().is_none()
            && matches!(folder.properties().has_sub_folders(), Ok(true))
        {
            self.fail(
                "hierarchy_table",
                format!("{label}: subfolders are declared but unreadable"),
            );
        }
        for id in children {
            let child =
                guard(|| store.open_folder(&store.properties().make_entry_id(NodeId::from(id))?));
            match child {
                Ok(child) => {
                    let name = child.properties().display_name().unwrap_or_else(|e| {
                        self.fail("folder_name", format!("{label}: node 0x{id:X}: {e}"));
                        format!("<unreadable 0x{id:X}>")
                    });
                    path.push(name);
                    self.folder(store, child.as_ref(), path, seen);
                    path.pop();
                }
                Err(e) => self.fail("folder", format!("{label}: node 0x{id:X}: {e}")),
            }
        }
    }

    fn folder_message(
        &mut self,
        store: &Rc<UnicodeStore>,
        table: Option<&Rc<dyn TableContext>>,
        id: u32,
        path: &[String],
    ) -> Value {
        let read = guard(|| {
            let entry_id = store.properties().make_entry_id(NodeId::from(id))?;
            UnicodeMessage::read(store.clone(), &entry_id, None)
        });
        match read {
            Ok(message) => self.message(message, path, 0),
            Err(e) => {
                self.unverified += 1;
                // The table row still says what kind of item could not be opened.
                let class = match table.and_then(|t| table_cell(t.as_ref(), id, MESSAGE_CLASS)) {
                    Some(PropertyValue::Unicode(class)) => Some(class.to_string()),
                    Some(PropertyValue::String8(class)) => Some(class.to_string()),
                    _ => None,
                };
                json!({"folder": path, "class": class, "props": {}, "recipients": [],
                    "attachments": [], "error": e})
            }
        }
    }

    fn message(&mut self, message: Rc<UnicodeMessage>, path: &[String], depth: usize) -> Value {
        let mut props = Map::new();
        for (id, value) in message.properties().iter() {
            self.property(&mut props, *id, value);
            // The one binary given in full: the consumer searches the HTML that Outlook displays.
            if let (HTML, PropertyValue::Binary(html)) = (*id, value) {
                if let Some(entry) = props.get_mut("0x1013") {
                    entry["base64"] = json!(base64(html.buffer()));
                }
            }
        }
        let class = props.get("0x001A").cloned().unwrap_or(Value::Null);

        let recipients: Vec<Value> = match message.recipient_table() {
            Some(table) => {
                let rows: Vec<_> = table.rows_matrix().collect();
                rows.into_iter()
                    .map(|row| self.recipient(table.as_ref(), row))
                    .collect()
            }
            None => Vec::new(),
        };
        let attachments: Vec<Value> = row_ids(message.attachment_table())
            .into_iter()
            .map(|id| self.attachment(&message, id, path, depth))
            .collect();

        json!({"folder": path, "class": class, "props": props, "recipients": recipients,
            "attachments": attachments})
    }

    fn recipient(&mut self, table: &dyn TableContext, row: &TableRowData) -> Value {
        let context = table.context();
        let cells = match guard(|| row.columns(context)) {
            Ok(cells) => cells,
            Err(e) => {
                self.unverified += 1;
                return json!({"type": null, "name": null, "address": null, "props": {}, "error": e});
            }
        };
        let mut props = Map::new();
        for (column, cell) in context.columns().iter().zip(cells) {
            let Some(cell) = cell else { continue };
            let read = match &cell {
                // An empty string or binary has no heap item to look up.
                TableRowColumnValue::Heap(heap) if u32::from(*heap) == 0 => Ok(PropertyValue::Null),
                _ => guard(|| table.read_column(&cell, column.prop_type())),
            };
            match read {
                Ok(value) => self.property(&mut props, column.prop_id(), &value),
                Err(e) => {
                    let key = self.key(column.prop_id());
                    let error = self.error(e);
                    props.insert(
                        key.unwrap_or_else(|| format!("0x{:04X}", column.prop_id())),
                        error,
                    );
                }
            }
        }
        let field = |key: &str| props.get(key).cloned().unwrap_or(Value::Null);
        let address = match field("0x3003") {
            Value::Null => field("0x39FE"),
            address => address,
        };
        json!({"type": field("0x0C15"), "name": field("0x3001"), "address": address, "props": props})
    }

    fn attachment(
        &mut self,
        message: &Rc<UnicodeMessage>,
        id: u32,
        path: &[String],
        depth: usize,
    ) -> Value {
        let attachment =
            match guard(|| UnicodeAttachment::read(message.clone(), NodeId::from(id), None)) {
                Ok(attachment) => attachment,
                Err(e) => {
                    self.unverified += 1;
                    // The table row still says which kind of attachment could not be read.
                    let cell = message
                        .attachment_table()
                        .and_then(|table| table_cell(table.as_ref(), id, ATTACH_METHOD));
                    let method = match cell {
                        Some(PropertyValue::Integer32(method)) => Some(method),
                        _ => None,
                    };
                    return json!({"method": method, "props": {}, "size": null, "sha256": null,
                    "message": null, "error": e});
                }
            };
        let mut props = Map::new();
        for (id, value) in attachment.properties().iter() {
            match (*id, value) {
                // The object itself is read into `message` or `sha256`.
                (ATTACH_DATA, PropertyValue::Object(object)) => {
                    let object = json!({"object": {"size": object.size()}});
                    props.insert(format!("0x{ATTACH_DATA:04X}"), object);
                }
                _ => self.property(&mut props, *id, value),
            }
        }
        let method = props.get("0x3705").cloned().unwrap_or(Value::Null);
        let (mut size, mut hash, mut embedded) = (Value::Null, Value::Null, Value::Null);
        match attachment.data() {
            Some(AttachmentData::Binary(data)) => {
                size = json!(data.buffer().len());
                hash = json!(sha256(data.buffer()));
            }
            Some(AttachmentData::Message(inner)) => {
                embedded = match inner.clone().into_any().downcast::<UnicodeMessage>() {
                    Ok(inner) if depth < MAX_DEPTH => self.message(inner, path, depth + 1),
                    Ok(_) => self.error("attached messages are nested too deeply"),
                    Err(_) => self.error("attached message is not from a Unicode PST"),
                };
            }
            // By reference, by web reference or none: the PST holds no content to hash.
            None => {}
        }
        json!({"method": method, "props": props, "size": size, "sha256": hash, "message": embedded})
    }

    /// The output key for a property ID, or `None` for a named property the map does not resolve.
    fn key(&self, id: u16) -> Option<String> {
        if id < 0x8000 {
            Some(format!("0x{id:04X}"))
        } else {
            self.names.get(&id).cloned()
        }
    }

    fn property(&mut self, props: &mut Map<String, Value>, id: u16, value: &PropertyValue) {
        let (key, value) = match self.key(id) {
            Some(key) if !props.contains_key(&key) => (key, self.value(value)),
            Some(key) => (
                format!("0x{id:04X}"),
                self.error(format!("a second property is also named {key}")),
            ),
            None => (
                format!("0x{id:04X}"),
                self.error("unresolved named property"),
            ),
        };
        props.insert(key, value);
    }

    fn value(&mut self, value: &PropertyValue) -> Value {
        use PropertyValue as P;
        match value {
            // Also how the crate returns a string or binary stored with no data.
            P::Null => Value::Null,
            P::Unsupported(t) => self.error(format!("unsupported property type 0x{t:04X}")),
            P::Integer16(v) => json!(v),
            P::Integer32(v) => json!(v),
            P::Integer64(v) | P::Currency(v) => json!(v),
            P::Boolean(v) => json!(v),
            P::ErrorCode(v) => json!({"errorCode": v}),
            P::Floating32(v) => self.number(f64::from(*v)),
            P::Floating64(v) | P::FloatingTime(v) => self.number(*v),
            P::Time(v) => json!(v.to_string()),
            P::Unicode(v) => self.utf16(v.buffer()),
            P::String8(v) => self.string8(v.buffer()),
            P::Guid(v) => json!(guid(v)),
            P::Binary(v) => binary(v.buffer()),
            P::Object(_) => self.error("object property content is not read"),
            P::MultipleInteger16(v) => json!(v),
            P::MultipleInteger32(v) => json!(v),
            P::MultipleInteger64(v) | P::MultipleCurrency(v) => json!(v),
            P::MultipleFloating32(v) => v.iter().map(|v| self.number(f64::from(*v))).collect(),
            P::MultipleFloating64(v) | P::MultipleFloatingTime(v) => {
                v.iter().map(|v| self.number(*v)).collect()
            }
            P::MultipleTime(v) => v.iter().map(|v| json!(v.to_string())).collect(),
            P::MultipleUnicode(v) => v.iter().map(|v| self.utf16(v.buffer())).collect(),
            P::MultipleString8(v) => v.iter().map(|v| self.string8(v.buffer())).collect(),
            P::MultipleGuid(v) => v.iter().map(|v| json!(guid(v))).collect(),
            P::MultipleBinary(v) => v.iter().map(|v| binary(v.buffer())).collect(),
        }
    }

    fn number(&mut self, value: f64) -> Value {
        if value.is_finite() {
            json!(value)
        } else {
            self.error(format!("not a finite number: {value}"))
        }
    }

    fn utf16(&mut self, units: &[u16]) -> Value {
        match String::from_utf16(units) {
            Ok(text) => json!(text),
            Err(e) => self.error(format!("invalid UTF-16: {e}")),
        }
    }

    /// The code page is not decoded, so only ASCII is certain. Guessing would hide a difference.
    fn string8(&mut self, bytes: &[u8]) -> Value {
        match std::str::from_utf8(bytes) {
            Ok(text) if text.is_ascii() => json!(text),
            _ => self.error(format!(
                "8-bit string outside ASCII, {} bytes, sha256 {}",
                bytes.len(),
                sha256(bytes)
            )),
        }
    }
}

fn row_ids(table: Option<&Rc<dyn TableContext>>) -> Vec<u32> {
    table.map_or_else(Vec::new, |t| {
        t.rows_matrix().map(|row| u32::from(row.id())).collect()
    })
}

/// One value of a table row, or `None` if the row has no readable value for the property.
fn table_cell(table: &dyn TableContext, row: u32, property: u16) -> Option<PropertyValue> {
    let context = table.context();
    let row = table.rows_matrix().find(|r| u32::from(r.id()) == row)?;
    let cells = guard(|| row.columns(context)).ok()?;
    let index = context
        .columns()
        .iter()
        .position(|c| c.prop_id() == property)?;
    let column = &context.columns()[index];
    guard(|| {
        table
            .read_column(cells[index].as_ref().ok_or("empty")?, column.prop_type())
            .map_err(|e| e.to_string())
    })
    .ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unreadable_values_are_errors_and_counted() {
        let mut dumper = Dumper::default();
        let mut props = Map::new();
        dumper.property(&mut props, 0x8001, &PropertyValue::Integer32(1));
        dumper.property(&mut props, 0x3704, &PropertyValue::Floating64(f64::NAN));
        let lone_surrogate = dumper.utf16(&[0xD800]);
        let latin1 = dumper.string8(&[0xE6]);

        assert!(props["0x8001"]["error"].is_string());
        assert!(props["0x3704"]["error"].is_string());
        assert!(lone_surrogate["error"].is_string());
        assert!(latin1["error"].is_string());
        assert_eq!(dumper.unverified, 4);
    }

    #[test]
    fn base64_matches_the_rfc_4648_vectors() {
        let encoded: Vec<_> = ["", "f", "fo", "foo", "foob", "fooba", "foobar"]
            .iter()
            .map(|s| base64(s.as_bytes()))
            .collect();
        assert_eq!(
            encoded,
            ["", "Zg==", "Zm8=", "Zm9v", "Zm9vYg==", "Zm9vYmE=", "Zm9vYmFy"]
        );
        assert_eq!(base64(&[0xFB, 0xFF, 0xFE]), "+//+");
    }

    #[test]
    fn named_property_uses_guid_and_name() {
        let mut dumper = Dumper::default();
        dumper
            .names
            .insert(0x8001, format!("{}:Keywords", guid(&PS_PUBLIC_STRINGS)));
        let mut props = Map::new();
        dumper.property(&mut props, 0x8001, &PropertyValue::Time(1));

        assert_eq!(
            props["{00020329-0000-0000-c000-000000000046}:Keywords"],
            "1"
        );
        assert_eq!(dumper.unverified, 0);
    }
}
