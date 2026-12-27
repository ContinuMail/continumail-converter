# Modifications to outlook-pst

| | |
| --- | --- |
| Crate | `outlook-pst` 1.2.0, published on crates.io |
| Source | https://github.com/microsoft/outlook-pst-rs, path `crates/pst`, commit `1397836e73b690dbb09663f66056012fced45ff9` (from the package's `.cargo_vcs_info.json`) |
| crates.io checksum (SHA-256 of the `.crate`) | `299eace9d895cc31490927d7de779f8e8f3deb5fb6bd1e68eb192aa1da19bd47` |
| License and author | MIT, Microsoft (from the package's `Cargo.toml`) |
| Copied | `src/`, `Cargo.toml`, `README.md`, `CHANGELOG.md` |
| Used through | `[patch.crates-io]` in `tools/pst-validate/Cargo.toml` |

`LICENSE` is the upstream repository's file, "Copyright (c) Microsoft Corporation.", taken from
https://raw.githubusercontent.com/microsoft/outlook-pst-rs/main/LICENSE (the published package
has none).

`Cargo.toml`, `README.md` and `CHANGELOG.md` are unchanged. `pst-validate` uses the reader to
judge our own writer, so the fixes are limited to what made it lose data without saying so or
fail to open what a PST holds.

## Changes

| File | Change | Reason |
| --- | --- | --- |
| `ltp/prop_type.rs` | Accept `0x000D` (PtypObject) | The enum had the type, the conversion did not. Attached messages and OLE objects could not be read, and the property list ended there. |
| `ltp/tree.rs` | Both B-tree record loops run to the end of the data and return the error of a record that does not parse | `while let Ok` ended the list at the first bad record, dropping it and every later one without an error. |
| `ltp/prop_context.rs` | New `Unsupported(type)` record and value variants; writing such a record is an error | An unknown type is now one visible value instead of the end of the list, and later properties are kept. |
| `messaging/named_prop.rs` | The four stream loops run to the end of the data and return errors; `stream_string` skips only the padding | Same silent loss. `stream_string` also skipped a whole extra entry length, so it lost entries. |
| `messaging/message.rs` | New `Message::into_any` | `Attachment::read` needs the concrete message, so attachments of an attached message could not be opened. |
| `messaging/attachment.rs` | Look for the attached message in the attachment's sub-node tree | It was looked for among the message's sub-nodes, where it is not. |
| `messaging/attachment.rs` | Release the file lock and block cache before reading the attached message | `read_embedded` takes both again. |
| `messaging/attachment.rs` | A by-value attachment whose data reads as Null is empty data | A zero-length value is stored with no data; the attachment could not be opened. |
| `messaging/folder.rs` | `Folder::try_table` returns the read error; `None` only when the node B-tree has no such node | An unreadable table looked like no table. |
| `messaging/message.rs` | A message without a sub-node tree is read; `has_sub_node_tree` and `attachment_nodes` added | Its properties were not readable at all, and an attachment with no table row was invisible. |
| `ltp/table_context.rs` | `TableContext::problems` and `check_rows` compare row index and rows both ways and find leftover bytes; `find_row` no longer panics on a bad row number | Rows could vanish without an error. |
| `ltp/prop_context.rs` | Values are parsed from all their bytes by `parse_property_value`; surplus, partial, odd or after-NUL data is an error | I/O and CRC errors ended a value early, and bytes were dropped. |
| `ltp/prop_context.rs` | `PtypMultipleGuid` is a packed array without a count | MS-PST 2.3.3.4.1 (v20250218) lists PtypGuid as a fixed-size base type whose count is size / 16. |
| `ltp/prop_context.rs` | New `Invalid(reason)` value; a heap reference of zero is Null only for variable-length types; a multi-block value must have the length it declares | One bad value is reported on its own, and no longer reads as empty or short. |
| `ltp/prop_context.rs` | `unique_records`: a repeated property ID is an error | The later record silently replaced the earlier one. |
| `ndb/block.rs` | `DataTree::declared_size` | Used by the length check above. |
| `messaging/named_prop.rs` | The GUID stream is read 16 bytes at a time | The value parser now takes all the bytes it is given. |
| `messaging/attachment.rs` | An unparsable by-value attachment keeps the reason | It was reported only as a wrong type. |
| `ltp/table_context.rs` | A multi-block table cell must have the length its data tree declares | It was accepted short or long, like a property before. |

Not changed, although known: OLE objects (method 6) are still looked for among the message's
sub-nodes and so are not opened; `lookup_guid` offsets the GUID index by three (`pst-validate`
does not call it).

## Every changed line

`diff -u` against the published 1.2.0 sources:

```diff
--- a/src/ltp/prop_context.rs
+++ b/src/ltp/prop_context.rs
@@ -6,7 +6,7 @@
     cell::RefCell,
     collections::BTreeMap,
     fmt::{Debug, Display},
-    io::{self, Cursor, Read, Write},
+    io::{self, Read, Write},
 };
 
 use super::{heap::*, prop_type::*, read_write::*, tree::*, *};
@@ -31,6 +31,8 @@
     Small(u32),
     Heap(HeapId),
     Node(NodeId),
+    /// A record of a property type this reader does not know, kept so that it is not lost.
+    Unsupported(u16),
 }
 
 impl PropertyValueRecord {
@@ -62,6 +64,7 @@
             PropertyValueRecord::Small(value) => write!(f, "Small(0x{value:08X})"),
             PropertyValueRecord::Heap(heap_id) => write!(f, "{heap_id:?}"),
             PropertyValueRecord::Node(node_id) => write!(f, "{node_id:?}"),
+            PropertyValueRecord::Unsupported(prop_type) => write!(f, "Unsupported(0x{prop_type:04X})"),
         }
     }
 }
@@ -72,6 +75,7 @@
             PropertyValueRecord::Small(value) => value,
             PropertyValueRecord::Heap(heap_id) => u32::from(heap_id),
             PropertyValueRecord::Node(node_id) => u32::from(node_id),
+            PropertyValueRecord::Unsupported(prop_type) => u32::from(prop_type),
         }
     }
 }
@@ -119,11 +123,16 @@
 impl HeapNodePageReadWrite for PropertyTreeRecordValue {
     fn read(f: &mut dyn Read) -> io::Result<Self> {
         // wPropType
-        let prop_type = f.read_u16::<LittleEndian>()?;
-        let prop_type = PropertyType::try_from(prop_type)?;
+        let raw_type = f.read_u16::<LittleEndian>()?;
 
         // dwValueHnid
         let value = f.read_u32::<LittleEndian>()?;
+        let Ok(prop_type) = PropertyType::try_from(raw_type) else {
+            return Ok(Self {
+                prop_type: PropertyType::Null,
+                value: PropertyValueRecord::Unsupported(raw_type),
+            });
+        };
         let value = match prop_type {
             PropertyType::Null => PropertyValueRecord::Small(0),
 
@@ -153,6 +162,9 @@
     }
 
     fn write(&self, f: &mut dyn Write) -> io::Result<()> {
+        if let PropertyValueRecord::Unsupported(prop_type) = self.value {
+            return Err(LtpError::InvalidPropertyType(prop_type).into());
+        }
         f.write_u16::<LittleEndian>(u16::from(self.prop_type))?;
         f.write_u32::<LittleEndian>(u32::from(self.value))
     }
@@ -364,6 +376,10 @@
     /// `PtypNull`: None: This property is a placeholder.
     #[default]
     Null,
+    /// A property of the given type, which this reader does not know. Its value is not read.
+    Unsupported(u16),
+    /// A stored value that could not be parsed, and why.
+    Invalid(String),
     /// `PtypInteger16`: 2 bytes; a 16-bit integer
     Integer16(i16),
     /// `PtypInteger32`: 4 bytes; a 32-bit integer
@@ -445,6 +461,7 @@
     fn from(value: &PropertyValue) -> Self {
         match value {
             PropertyValue::Null => PropertyType::Null,
+            PropertyValue::Unsupported(_) | PropertyValue::Invalid(_) => PropertyType::Null,
             PropertyValue::Integer16(_) => PropertyType::Integer16,
             PropertyValue::Integer32(_) => PropertyType::Integer32,
             PropertyValue::Floating32(_) => PropertyType::Floating32,
@@ -476,307 +493,185 @@
     }
 }
 
-impl PropertyValueReadWrite for PropertyValue {
-    fn read(f: &mut dyn Read, prop_type: PropertyType) -> io::Result<Self> {
-        match prop_type {
-            PropertyType::Floating64 => {
-                let value = f.read_f64::<LittleEndian>()?;
-                Ok(Self::Floating64(value))
-            }
-
-            PropertyType::Currency => {
-                let value = f.read_i64::<LittleEndian>()?;
-                Ok(Self::Currency(value))
-            }
-
-            PropertyType::FloatingTime => {
-                let value = f.read_f64::<LittleEndian>()?;
-                Ok(Self::FloatingTime(value))
-            }
-
-            PropertyType::Integer64 => {
-                let value = f.read_i64::<LittleEndian>()?;
-                Ok(Self::Integer64(value))
-            }
-
-            PropertyType::String8 => {
-                let mut buffer = Vec::new();
-                f.read_to_end(&mut buffer)?;
-                if let Some(end) = buffer.iter().position(|&b| b == 0) {
-                    buffer.truncate(end);
-                }
-                Ok(Self::String8(String8Value { buffer }))
-            }
-
-            PropertyType::Unicode => {
-                let mut buffer = Vec::new();
-                while let Ok(ch) = f.read_u16::<LittleEndian>() {
-                    if ch == 0 {
-                        break;
-                    }
-                    buffer.push(ch);
-                }
-                Ok(Self::Unicode(UnicodeValue { buffer }))
-            }
-
-            PropertyType::Time => {
-                let value = f.read_i64::<LittleEndian>()?;
-                Ok(Self::Time(value))
-            }
-
-            PropertyType::Guid => {
-                let data1 = f.read_u32::<LittleEndian>()?;
-                let data2 = f.read_u16::<LittleEndian>()?;
-                let data3 = f.read_u16::<LittleEndian>()?;
-                let mut data4 = [0; 8];
-                f.read_exact(&mut data4)?;
-                Ok(Self::Guid(GuidValue {
-                    data1,
-                    data2,
-                    data3,
-                    data4,
-                }))
-            }
-
-            PropertyType::Binary => {
-                let mut buffer = Vec::new();
-                f.read_to_end(&mut buffer)?;
-                Ok(Self::Binary(BinaryValue { buffer }))
-            }
-
-            PropertyType::Object => {
-                let node_id = NodeId::read(f)?;
-                let size = f.read_u32::<LittleEndian>()?;
-                Ok(Self::Object(ObjectValue { node_id, size }))
-            }
-
-            PropertyType::MultipleInteger16 => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_i16::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleInteger16(values))
-            }
-
-            PropertyType::MultipleInteger32 => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_i32::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleInteger32(values))
-            }
-
-            PropertyType::MultipleFloating32 => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_f32::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleFloating32(values))
-            }
-
-            PropertyType::MultipleFloating64 => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_f64::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleFloating64(values))
-            }
-
-            PropertyType::MultipleCurrency => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_i64::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleCurrency(values))
-            }
-
-            PropertyType::MultipleFloatingTime => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_f64::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleFloatingTime(values))
-            }
-
-            PropertyType::MultipleInteger64 => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_i64::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleInteger64(values))
-            }
-
-            PropertyType::MultipleString8 => {
-                // ulCount
-                let count = f.read_u32::<LittleEndian>()? as usize;
-
-                // rgulDataOffsets
-                let mut offsets = Vec::with_capacity(count);
-                for _ in 0..count {
-                    offsets.push(f.read_u32::<LittleEndian>()? as usize);
-                }
-
-                // rgDataItems
-                let mut start = (offsets.len() + 1) * mem::size_of::<u32>();
-                let mut values = Vec::with_capacity(offsets.len());
-                for i in 0..offsets.len() {
-                    let next = offsets[i];
-                    if next != start {
-                        return Err(LtpError::InvalidMultiValuePropertyOffset(next).into());
-                    }
-
-                    let mut buffer = if i < offsets.len() - 1 {
-                        let next = offsets[i + 1];
-                        if next < start {
-                            return Err(LtpError::InvalidMultiValuePropertyOffset(next).into());
-                        }
-
-                        if next > start {
-                            let mut buffer = vec![0; next - start];
-                            start = next;
-                            f.read_exact(&mut buffer)?;
-                            buffer
-                        } else {
-                            Default::default()
-                        }
-                    } else {
-                        let mut buffer = Vec::new();
-                        f.read_to_end(&mut buffer)?;
-                        buffer
-                    };
-
-                    if let Some(end) = buffer.iter().position(|&b| b == 0) {
-                        buffer.truncate(end);
-                    }
-
-                    values.push(String8Value { buffer });
-                }
-
-                Ok(Self::MultipleString8(values))
-            }
-
-            PropertyType::MultipleUnicode => {
-                // ulCount
-                let count = f.read_u32::<LittleEndian>()? as usize;
-
-                // rgulDataOffsets
-                let mut offsets = Vec::with_capacity(count);
-                for _ in 0..count {
-                    offsets.push(f.read_u32::<LittleEndian>()? as usize);
-                }
-
-                // rgDataItems
-                let mut start = (offsets.len() + 1) * mem::size_of::<u32>();
-                let mut values = Vec::with_capacity(offsets.len());
-                for i in 0..offsets.len() {
-                    let next = offsets[i];
-                    if next != start {
-                        return Err(LtpError::InvalidMultiValuePropertyOffset(next).into());
-                    }
-
-                    let mut buffer = Vec::new();
-                    if i < offsets.len() - 1 {
-                        let next = offsets[i + 1];
-                        if next < start {
-                            return Err(LtpError::InvalidMultiValuePropertyOffset(next).into());
-                        }
-
-                        while start < next {
-                            let ch = f.read_u16::<LittleEndian>()?;
-                            buffer.push(ch);
-                            start += mem::size_of::<u16>();
-                        }
-                    } else {
-                        while let Ok(ch) = f.read_u16::<LittleEndian>() {
-                            buffer.push(ch);
-                        }
-                    };
-
-                    if let Some(end) = buffer.iter().position(|&ch| ch == 0) {
-                        buffer.truncate(end);
-                    }
-
-                    values.push(UnicodeValue { buffer });
-                }
-
-                Ok(Self::MultipleUnicode(values))
-            }
-
-            PropertyType::MultipleTime => {
-                let mut values = Vec::new();
-                while let Ok(value) = f.read_i64::<LittleEndian>() {
-                    values.push(value);
-                }
-                Ok(Self::MultipleTime(values))
-            }
-
-            PropertyType::MultipleGuid => {
-                let count = f.read_u32::<LittleEndian>()? as usize;
-                let mut values = Vec::with_capacity(count);
-                for _ in 0..count {
-                    let data1 = f.read_u32::<LittleEndian>()?;
-                    let data2 = f.read_u16::<LittleEndian>()?;
-                    let data3 = f.read_u16::<LittleEndian>()?;
-                    let mut data4 = [0; 8];
-                    f.read_exact(&mut data4)?;
-                    values.push(GuidValue {
-                        data1,
-                        data2,
-                        data3,
-                        data4,
-                    });
-                }
-
-                Ok(Self::MultipleGuid(values))
-            }
-
-            PropertyType::MultipleBinary => {
-                // ulCount
-                let count = f.read_u32::<LittleEndian>()? as usize;
-
-                // rgulDataOffsets
-                let mut offsets = Vec::with_capacity(count);
-                for _ in 0..count {
-                    offsets.push(f.read_u32::<LittleEndian>()? as usize);
-                }
-
-                // rgDataItems
-                let mut start = (offsets.len() + 1) * mem::size_of::<u32>();
-                let mut values = Vec::with_capacity(offsets.len());
-                for i in 0..offsets.len() {
-                    let next = offsets[i];
-                    if next != start {
-                        return Err(LtpError::InvalidMultiValuePropertyOffset(next).into());
-                    }
-
-                    let buffer = if i < offsets.len() - 1 {
-                        let next = offsets[i + 1];
-                        if next < start {
-                            return Err(LtpError::InvalidMultiValuePropertyOffset(next).into());
-                        }
-
-                        if next > start {
-                            let mut buffer = vec![0; next - start];
-                            start = next;
-                            f.read_exact(&mut buffer)?;
-                            buffer
-                        } else {
-                            Default::default()
-                        }
-                    } else {
-                        let mut buffer = Vec::new();
-                        f.read_to_end(&mut buffer)?;
-                        buffer
-                    };
-
-                    values.push(BinaryValue { buffer });
-                }
-
-                Ok(Self::MultipleBinary(values))
-            }
+fn invalid_data(message: impl Into<String>) -> io::Error {
+    io::Error::new(io::ErrorKind::InvalidData, message.into())
+}
 
-            _ => Err(LtpError::InvalidVariableLengthPropertyType(prop_type).into()),
+/// The elements of a packed array of `N`-byte values.
+fn elements<const N: usize>(bytes: &[u8]) -> io::Result<Vec<[u8; N]>> {
+    let chunks = bytes.chunks_exact(N);
+    if !chunks.remainder().is_empty() {
+        return Err(invalid_data(format!(
+            "{} bytes is not a whole number of {N}-byte elements",
+            bytes.len()
+        )));
+    }
+    Ok(chunks.filter_map(|c| c.try_into().ok()).collect())
+}
+
+fn single<const N: usize>(bytes: &[u8]) -> io::Result<[u8; N]> {
+    bytes.try_into().map_err(|_| {
+        invalid_data(format!("value is {} bytes instead of {N}", bytes.len()))
+    })
+}
+
+/// The items of a multi-valued property with variable-size elements (MS-PST 2.3.3.4.2).
+fn items(bytes: &[u8]) -> io::Result<Vec<&[u8]>> {
+    let word = |i: usize| {
+        bytes
+            .get(i * 4..i * 4 + 4)
+            .and_then(|b| b.try_into().ok())
+            .map(|b| u32::from_le_bytes(b) as usize)
+            .ok_or_else(|| invalid_data("multi-valued property is cut off"))
+    };
+    let count = word(0)?;
+    if count >= bytes.len() / 4 {
+        return Err(invalid_data("multi-valued property is cut off"));
+    }
+    let header = (count + 1) * 4;
+    let mut offsets = (1..=count).map(word).collect::<io::Result<Vec<_>>>()?;
+    offsets.push(bytes.len());
+    if offsets[0] != header {
+        return Err(LtpError::InvalidMultiValuePropertyOffset(offsets[0]).into());
+    }
+    offsets
+        .windows(2)
+        .map(|w| {
+            bytes
+                .get(w[0]..w[1])
+                .ok_or_else(|| LtpError::InvalidMultiValuePropertyOffset(w[1]).into())
+        })
+        .collect()
+}
+
+/// Removes the one terminator a string may have. Anything after a NUL would be lost.
+fn terminated<T: Copy + Default + PartialEq>(mut text: Vec<T>) -> io::Result<Vec<T>> {
+    if text.last() == Some(&T::default()) {
+        text.pop();
+    }
+    if text.contains(&T::default()) {
+        return Err(invalid_data("string has data after a NUL"));
+    }
+    Ok(text)
+}
+
+fn unicode(bytes: &[u8]) -> io::Result<UnicodeValue> {
+    let units = elements::<2>(bytes)?.into_iter().map(u16::from_le_bytes);
+    let buffer = terminated(units.collect())?;
+    Ok(UnicodeValue { buffer })
+}
+
+fn string8(bytes: &[u8]) -> io::Result<String8Value> {
+    let buffer = terminated(bytes.to_vec())?;
+    Ok(String8Value { buffer })
+}
+
+fn guid_value(b: [u8; 16]) -> GuidValue {
+    GuidValue {
+        data1: u32::from_le_bytes([b[0], b[1], b[2], b[3]]),
+        data2: u16::from_le_bytes([b[4], b[5]]),
+        data3: u16::from_le_bytes([b[6], b[7]]),
+        data4: [b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]],
+    }
+}
+
+/// Parses the whole of `bytes`: surplus and missing bytes are errors.
+pub fn parse_property_value(bytes: &[u8], prop_type: PropertyType) -> io::Result<PropertyValue> {
+    use PropertyValue as V;
+    macro_rules! array {
+        ($variant:ident, $t:ty) => {
+            V::$variant(
+                elements(bytes)?
+                    .into_iter()
+                    .map(<$t>::from_le_bytes)
+                    .collect(),
+            )
+        };
+    }
+    Ok(match prop_type {
+        PropertyType::Floating64 => V::Floating64(f64::from_le_bytes(single(bytes)?)),
+        PropertyType::Currency => V::Currency(i64::from_le_bytes(single(bytes)?)),
+        PropertyType::FloatingTime => V::FloatingTime(f64::from_le_bytes(single(bytes)?)),
+        PropertyType::Integer64 => V::Integer64(i64::from_le_bytes(single(bytes)?)),
+        PropertyType::Time => V::Time(i64::from_le_bytes(single(bytes)?)),
+        PropertyType::Guid => V::Guid(guid_value(single(bytes)?)),
+        PropertyType::String8 => V::String8(string8(bytes)?),
+        PropertyType::Unicode => V::Unicode(unicode(bytes)?),
+        PropertyType::Binary => V::Binary(BinaryValue {
+            buffer: bytes.to_vec(),
+        }),
+        PropertyType::Object => {
+            let record: [u8; 8] = single(bytes)?;
+            let mut cursor = io::Cursor::new(record);
+            let node_id = NodeId::read(&mut cursor)?;
+            let size = cursor.read_u32::<LittleEndian>()?;
+            V::Object(ObjectValue { node_id, size })
+        }
+        PropertyType::MultipleInteger16 => array!(MultipleInteger16, i16),
+        PropertyType::MultipleInteger32 => array!(MultipleInteger32, i32),
+        PropertyType::MultipleFloating32 => array!(MultipleFloating32, f32),
+        PropertyType::MultipleFloating64 => array!(MultipleFloating64, f64),
+        PropertyType::MultipleCurrency => array!(MultipleCurrency, i64),
+        PropertyType::MultipleFloatingTime => array!(MultipleFloatingTime, f64),
+        PropertyType::MultipleInteger64 => array!(MultipleInteger64, i64),
+        PropertyType::MultipleTime => array!(MultipleTime, i64),
+        // MS-PST 2.3.3.4.1: PtypGuid is fixed-size, so there is no count before the elements.
+        PropertyType::MultipleGuid => {
+            V::MultipleGuid(elements(bytes)?.into_iter().map(guid_value).collect())
         }
+        PropertyType::MultipleString8 => V::MultipleString8(
+            items(bytes)?
+                .into_iter()
+                .map(string8)
+                .collect::<io::Result<_>>()?,
+        ),
+        PropertyType::MultipleUnicode => V::MultipleUnicode(
+            items(bytes)?
+                .into_iter()
+                .map(unicode)
+                .collect::<io::Result<_>>()?,
+        ),
+        PropertyType::MultipleBinary => V::MultipleBinary(
+            items(bytes)?
+                .into_iter()
+                .map(|item| BinaryValue {
+                    buffer: item.to_vec(),
+                })
+                .collect(),
+        ),
+        _ => return Err(LtpError::InvalidVariableLengthPropertyType(prop_type).into()),
+    })
+}
+
+/// What a property stored as heap ID zero means: an empty value, for types that can be empty.
+pub fn zero_reference(prop_type: PropertyType) -> PropertyValue {
+    use PropertyType as T;
+    match prop_type {
+        T::String8
+        | T::Unicode
+        | T::Binary
+        | T::MultipleInteger16
+        | T::MultipleInteger32
+        | T::MultipleFloating32
+        | T::MultipleFloating64
+        | T::MultipleCurrency
+        | T::MultipleFloatingTime
+        | T::MultipleInteger64
+        | T::MultipleString8
+        | T::MultipleUnicode
+        | T::MultipleTime
+        | T::MultipleGuid
+        | T::MultipleBinary => PropertyValue::Null,
+        _ => PropertyValue::Invalid(format!("{prop_type:?} value has a zero reference")),
+    }
+}
+
+impl PropertyValueReadWrite for PropertyValue {
+    fn read(f: &mut dyn Read, prop_type: PropertyType) -> io::Result<Self> {
+        // All bytes first, so that an I/O or CRC error is never taken for the end of the value.
+        let mut bytes = Vec::new();
+        f.read_to_end(&mut bytes)?;
+        parse_property_value(&bytes, prop_type)
     }
 
     fn write(&self, f: &mut dyn Write) -> io::Result<()> {
@@ -1012,17 +907,12 @@
     }
 
     fn properties(&self) -> io::Result<BTreeMap<PropertyTreeRecordKey, PropertyTreeRecordValue>> {
-        Ok(self
-            .tree
-            .entries()?
-            .into_iter()
-            .map(|entry| {
-                (
-                    entry.key(),
-                    PropertyTreeRecordValue::new(entry.data().prop_type(), entry.data().value()),
-                )
-            })
-            .collect())
+        unique_records(self.tree.entries()?.into_iter().map(|entry| {
+            (
+                entry.key(),
+                PropertyTreeRecordValue::new(entry.data().prop_type(), entry.data().value()),
+            )
+        }))
     }
 
     fn read_property<R: PstReader>(
@@ -1036,12 +926,11 @@
         match value.value() {
             PropertyValueRecord::Heap(heap_id) => {
                 if u32::from(heap_id) == 0 {
-                    return Ok(PropertyValue::Null);
+                    return Ok(zero_reference(value.prop_type()));
                 }
 
                 let data = self.tree.heap().find_entry(heap_id)?;
-                let mut cursor = Cursor::new(data);
-                PropertyValueReadWrite::read(&mut cursor, value.prop_type())
+                Ok(parsed(data, value.prop_type()))
             }
             PropertyValueRecord::Node(sub_node_id) => {
                 let sub_node =
@@ -1063,10 +952,19 @@
                 let result = data_tree
                     .reader(f, encoding, block_btree, page_cache, &mut block_cache)
                     .and_then(|mut r| r.read_to_end(&mut data));
+                let declared = data_tree.declared_size();
                 block_cache.insert(block.block().block(), data_tree);
                 let _ = result?;
-                let mut cursor = Cursor::new(data);
-                PropertyValueReadWrite::read(&mut cursor, value.prop_type())
+                Ok(match declared {
+                    Some(size) if size != data.len() => PropertyValue::Invalid(format!(
+                        "value declares {size} bytes and holds {}",
+                        data.len()
+                    )),
+                    _ => parsed(&data, value.prop_type()),
+                })
+            }
+            PropertyValueRecord::Unsupported(prop_type) => {
+                Ok(PropertyValue::Unsupported(prop_type))
             }
             small => small
                 .small_value(value.prop_type())
@@ -1075,6 +973,24 @@
     }
 }
 
+/// A value that cannot be parsed is reported on its own, so the other properties still read.
+fn parsed(bytes: &[u8], prop_type: PropertyType) -> PropertyValue {
+    parse_property_value(bytes, prop_type).unwrap_or_else(|e| PropertyValue::Invalid(e.to_string()))
+}
+
+/// Collects a property context's records. A repeated ID would replace a value without a trace.
+pub fn unique_records<V>(
+    entries: impl IntoIterator<Item = (u16, V)>,
+) -> io::Result<BTreeMap<u16, V>> {
+    let mut records = BTreeMap::new();
+    for (id, record) in entries {
+        if records.insert(id, record).is_some() {
+            return Err(invalid_data(format!("property 0x{id:04X} appears twice")));
+        }
+    }
+    Ok(records)
+}
+
 pub struct UnicodePropertyContext {
     inner: PropertyContextInner<UnicodePstFile>,
 }
--- a/src/ltp/prop_type.rs
+++ b/src/ltp/prop_type.rs
@@ -102,6 +102,7 @@
             0x0007 => Ok(Self::FloatingTime),
             0x000A => Ok(Self::ErrorCode),
             0x000B => Ok(Self::Boolean),
+            0x000D => Ok(Self::Object),
             0x0014 => Ok(Self::Integer64),
             0x001E => Ok(Self::String8),
             0x001F => Ok(Self::Unicode),
--- a/src/ltp/table_context.rs
+++ b/src/ltp/table_context.rs
@@ -828,6 +828,40 @@
         value: &TableRowColumnValue,
         prop_type: PropertyType,
     ) -> io::Result<PropertyValue>;
+    /// Where the row index and the row matrix disagree. Empty for a sound table.
+    fn problems(&self) -> &[String];
+}
+
+/// Compares the row matrix (row IDs in order) with the row index (row ID, row number) both ways,
+/// and finds bytes in a row data block that belong to no row.
+pub fn check_rows(
+    matrix: &[u32],
+    index: &[(u32, u32)],
+    block_lengths: &[usize],
+    row_size: usize,
+) -> Vec<String> {
+    let mut problems = Vec::new();
+    let mut listed = BTreeMap::new();
+    for &(id, row) in index {
+        if listed.insert(id, row).is_some() {
+            problems.push(format!("row index lists row 0x{id:X} twice"));
+        } else if matrix.get(row as usize) != Some(&id) {
+            problems.push(format!("row 0x{id:X} is in the row index but not in the rows"));
+        }
+    }
+    for (row, id) in matrix.iter().enumerate() {
+        if listed.get(id).map(|&r| r as usize) != Some(row) {
+            problems.push(format!("row 0x{id:X} is in the rows but not in the row index"));
+        }
+    }
+    for &length in block_lengths {
+        // Rows never span blocks, so a full data block ends in padding.
+        let left = length.checked_rem(row_size).unwrap_or(length);
+        if left != 0 && length < 8176 {
+            problems.push(format!("{left} bytes left over after the last row"));
+        }
+    }
+    problems
 }
 
 struct TableContextInner<Pst, RowIndex, RowIndexTree>
@@ -843,6 +877,7 @@
     heap: <Pst as PstFile>::HeapNode,
     row_index: BTreeMap<TableRowId, RowIndex>,
     rows: Vec<TableRowData>,
+    problems: Vec<String>,
     block_cache: RefCell<DataBlockCache<Pst>>,
     _phantom: PhantomData<RowIndexTree>,
 }
@@ -914,7 +949,8 @@
         let mut cursor = Cursor::new(heap.find_entry(header.user_root())?);
         let context = TableContextInfo::read(&mut cursor)?;
 
-        let rows = if let Some(rows) = context.rows {
+        let mut block_lengths = Vec::new();
+        let rows: Vec<TableRowData> = if let Some(rows) = context.rows {
             match rows.id_type() {
                 Ok(NodeIdType::HeapNode) => {
                     let rows: u32 = rows.into();
@@ -954,6 +990,7 @@
             }
             .into_iter()
             .map(|data| {
+                block_lengths.push(data.len());
                 let row_count = data.len() / context.end_existence_bitmap() as usize;
                 let mut cursor = Cursor::new(data);
                 let mut rows = Vec::with_capacity(row_count);
@@ -972,11 +1009,19 @@
         };
 
         let row_index_tree = RowIndexTree::new(heap, context.row_index);
-        let row_index = row_index_tree
+        let entries: Vec<_> = row_index_tree
             .entries()?
             .into_iter()
             .map(|entry| (entry.key(), entry.data()))
             .collect();
+        let matrix: Vec<u32> = rows.iter().map(|row| <u32 as From<TableRowId>>::from(row.id())).collect();
+        let index: Vec<(u32, u32)> = entries
+            .iter()
+            .map(|&(id, row)| (<u32 as From<TableRowId>>::from(id), u32::from(row)))
+            .collect();
+        let row_size = context.end_existence_bitmap() as usize;
+        let problems = check_rows(&matrix, &index, &block_lengths, row_size);
+        let row_index = entries.into_iter().collect();
         let heap = row_index_tree.into();
 
         Ok(Self {
@@ -986,6 +1031,7 @@
             heap,
             row_index,
             rows,
+            problems,
             block_cache: RefCell::new(block_cache),
             _phantom: PhantomData,
         })
@@ -1032,6 +1078,7 @@
                     Some(data_tree) => data_tree,
                     None => DataTree::read(file, encoding, &block)?,
                 };
+                let declared = data_tree.declared_size();
                 let result = data_tree
                     .reader(
                         file,
@@ -1040,7 +1087,20 @@
                         &mut page_cache,
                         &mut block_cache,
                     )
-                    .and_then(|mut r| PropertyValueReadWrite::read(&mut r, prop_type));
+                    .and_then(|mut r| {
+                        let mut data = Vec::new();
+                        r.read_to_end(&mut data)?;
+                        match declared {
+                            Some(size) if size != data.len() => Err(io::Error::new(
+                                io::ErrorKind::InvalidData,
+                                format!(
+                                    "value declares {size} bytes and holds {}",
+                                    data.len()
+                                ),
+                            )),
+                            _ => PropertyValueReadWrite::read(&mut Cursor::new(data), prop_type),
+                        }
+                    });
                 block_cache.insert(block.block().block(), data_tree);
                 result
             }
@@ -1082,7 +1142,10 @@
             .row_index
             .get(&id)
             .ok_or(LtpError::TableRowIdNotFound(u32::from(id)))?;
-        Ok(&self.inner.rows[u32::from(*index) as usize])
+        self.inner
+            .rows
+            .get(u32::from(*index) as usize)
+            .ok_or(LtpError::TableRowIdNotFound(u32::from(id)))
     }
 
     fn read_column(
@@ -1092,6 +1155,10 @@
     ) -> io::Result<PropertyValue> {
         self.inner.read_column(value, prop_type)
     }
+
+    fn problems(&self) -> &[String] {
+        &self.inner.problems
+    }
 }
 
 impl TableContextReadWrite<UnicodePstFile> for UnicodeTableContext {
@@ -1138,7 +1205,10 @@
             .row_index
             .get(&id)
             .ok_or(LtpError::TableRowIdNotFound(u32::from(id)))?;
-        Ok(&self.inner.rows[u32::from(*index) as usize])
+        self.inner
+            .rows
+            .get(u32::from(*index) as usize)
+            .ok_or(LtpError::TableRowIdNotFound(u32::from(id)))
     }
 
     fn read_column(
@@ -1148,6 +1218,10 @@
     ) -> io::Result<PropertyValue> {
         self.inner.read_column(value, prop_type)
     }
+
+    fn problems(&self) -> &[String] {
+        &self.inner.problems
+    }
 }
 
 impl TableContextReadWrite<AnsiPstFile> for AnsiTableContext {
--- a/src/ltp/tree.rs
+++ b/src/ltp/tree.rs
@@ -244,8 +244,10 @@
 
         while level > 0 {
             for heap_id in mem::take(&mut next_level).into_iter() {
-                let mut cursor = Cursor::new(self.heap.find_entry(heap_id)?);
-                while let Ok(row) = HeapTreeIntermediateEntry::<K>::read(&mut cursor) {
+                let data = self.heap.find_entry(heap_id)?;
+                let mut cursor = Cursor::new(data);
+                while cursor.position() < data.len() as u64 {
+                    let row = HeapTreeIntermediateEntry::<K>::read(&mut cursor)?;
                     next_level.push(row.next_level());
                 }
             }
@@ -255,9 +257,10 @@
 
         let mut results = Vec::new();
         for heap_id in mem::take(&mut next_level).into_iter() {
-            let mut cursor = Cursor::new(self.heap.find_entry(heap_id)?);
-            while let Ok(row) = HeapTreeLeafEntry::<K, V>::read(&mut cursor) {
-                results.push(row);
+            let data = self.heap.find_entry(heap_id)?;
+            let mut cursor = Cursor::new(data);
+            while cursor.position() < data.len() as u64 {
+                results.push(HeapTreeLeafEntry::<K, V>::read(&mut cursor)?);
             }
         }
 
--- a/src/messaging/attachment.rs
+++ b/src/messaging/attachment.rs
@@ -11,7 +11,7 @@
         read_write::*,
     },
     ndb::{
-        block::{DataTree, IntermediateTreeBlock},
+        block::{DataTree, IntermediateTreeBlock, SubNodeTree},
         block_id::BlockId,
         header::Header,
         node_id::{NodeId, NodeIdType},
@@ -177,6 +177,13 @@
     <<Pst as PstFile>::DataTreeBlock as IntermediateTreeBlock>::Entry:
         IntermediateTreeEntryReadWrite,
     <Pst as PstFile>::DataBlock: BlockReadWrite + Clone,
+    <Pst as PstFile>::SubNodeTreeBlockHeader: IntermediateTreeHeaderReadWrite,
+    <Pst as PstFile>::SubNodeTreeBlock: IntermediateTreeBlockReadWrite,
+    <<Pst as PstFile>::SubNodeTreeBlock as IntermediateTreeBlock>::Entry:
+        IntermediateTreeEntryReadWrite,
+    <Pst as PstFile>::SubNodeBlock: IntermediateTreeBlockReadWrite,
+    <<Pst as PstFile>::SubNodeBlock as IntermediateTreeBlock>::Entry:
+        IntermediateTreeEntryReadWrite,
     <Pst as PstFile>::HeapNode: HeapNodeReadWrite<Pst>,
     <Pst as PstFile>::PropertyTree: HeapTreeReadWrite<Pst>,
     <Pst as PstFile>::PropertyContext: PropertyContextReadWrite<Pst>,
@@ -202,11 +209,11 @@
         let root = header.root();
 
         let (properties, data) = {
-            let mut file = pst
+            let mut guard = pst
                 .reader()
                 .lock()
                 .map_err(|_| MessagingError::FailedToLockFile)?;
-            let file = &mut *file;
+            let file = &mut *guard;
 
             let encoding = header.crypt_method();
             let block_btree = <<Pst as PstFile>::BlockBTree as RootBTreeReadWrite>::read(
@@ -227,6 +234,7 @@
 
             let mut page_cache = pst.block_cache();
             let data = node.data();
+            let attachment_sub_nodes = node.sub_node();
             let heap = <<Pst as PstFile>::HeapNode as HeapNodeReadWrite<Pst>>::read(
                 file,
                 &block_btree,
@@ -254,11 +262,18 @@
             let attachment_method = AttachmentMethod::try_from(properties.attachment_method()?)?;
             let data = match attachment_method {
                 AttachmentMethod::ByValue => {
+                    // A zero-length value is stored with no data and reads as Null.
+                    let empty = BinaryValue::default();
                     let binary_data = match properties
                         .get(0x3701)
                         .ok_or(MessagingError::AttachmentMessageObjectDataNotFound)?
                     {
                         PropertyValue::Binary(value) => value,
+                        PropertyValue::Null => &empty,
+                        // Keep why the value could not be read.
+                        PropertyValue::Invalid(why) => {
+                            return Err(io::Error::new(io::ErrorKind::InvalidData, why.clone()))
+                        }
                         invalid => {
                             return Err(MessagingError::InvalidMessageObjectData(
                                 PropertyType::from(invalid),
@@ -283,9 +298,14 @@
                     };
 
                     let sub_node = object_data.node();
-                    let node = message
-                        .sub_nodes()
-                        .get(&sub_node)
+                    // The attached message is in the attachment's own sub-node tree.
+                    let root = attachment_sub_nodes
+                        .ok_or(MessagingError::AttachmentSubNodeNotFound(sub_node))?;
+                    let block =
+                        block_btree.find_entry(file, root.search_key(), &mut page_cache)?;
+                    let node = SubNodeTree::<Pst>::read(file, &block)?
+                        .entries(file, &block_btree, &mut page_cache)?
+                        .find(|entry| entry.node() == sub_node)
                         .ok_or(MessagingError::AttachmentSubNodeNotFound(sub_node))?;
                     let node = <<Pst as PstFile>::NodeBTreeEntry as NodeBTreeEntryReadWrite>::new(
                         node.node(),
@@ -293,6 +313,9 @@
                         node.sub_node(),
                         None,
                     );
+                    // read_embedded takes the file lock and the block cache itself.
+                    drop(page_cache);
+                    drop(guard);
                     let message =
                         <<Pst as PstFile>::Message as MessageReadWrite<Pst>>::read_embedded(
                             store.clone(),
--- a/src/messaging/folder.rs
+++ b/src/messaging/folder.rs
@@ -18,6 +18,7 @@
         page::{BTreePage, NodeBTreeEntry, RootBTree},
         read_write::*,
         root::Root,
+        NdbError,
     },
     AnsiPstFile, PstFile, PstFileLock, UnicodePstFile,
 };
@@ -105,6 +106,8 @@
     fn hierarchy_table(&self) -> Option<&Rc<dyn TableContext>>;
     fn contents_table(&self) -> Option<&Rc<dyn TableContext>>;
     fn associated_table(&self) -> Option<&Rc<dyn TableContext>>;
+    /// Like the three above, but `None` only when the folder has no such node.
+    fn try_table(&self, table: NodeIdType) -> io::Result<Option<Rc<dyn TableContext>>>;
 }
 
 struct FolderInner<Pst>
@@ -259,10 +262,18 @@
             let node_key: <Pst as PstFile>::BTreeKey = u32::from(node_id).into();
             let mut node_page_cache = pst.node_cache();
 
-            let Ok(node) = node_btree.find_entry(file, node_key, &mut node_page_cache) else {
-                return Ok(None);
-            };
-            node
+            match node_btree.find_entry(file, node_key, &mut node_page_cache) {
+                Ok(node) => node,
+                Err(e)
+                    if matches!(
+                        e.get_ref().and_then(|e| e.downcast_ref()),
+                        Some(NdbError::BTreePageNotFound(_))
+                    ) =>
+                {
+                    return Ok(None)
+                }
+                Err(e) => return Err(e),
+            }
         };
 
         Ok(Some(
@@ -322,6 +333,10 @@
     fn associated_table(&self) -> Option<&Rc<dyn TableContext>> {
         self.inner.associated_table()
     }
+
+    fn try_table(&self, table: NodeIdType) -> io::Result<Option<Rc<dyn TableContext>>> {
+        self.inner.read_table(table)
+    }
 }
 
 impl FolderReadWrite<UnicodePstFile> for UnicodeFolder {
@@ -361,6 +376,10 @@
     fn associated_table(&self) -> Option<&Rc<dyn TableContext>> {
         self.inner.associated_table()
     }
+
+    fn try_table(&self, table: NodeIdType) -> io::Result<Option<Rc<dyn TableContext>>> {
+        self.inner.read_table(table)
+    }
 }
 
 impl FolderReadWrite<AnsiPstFile> for AnsiFolder {
--- a/src/messaging/message.rs
+++ b/src/messaging/message.rs
@@ -1,6 +1,6 @@
 //! ## [Message Objects](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-pst/1042af37-aaa4-4edc-bffd-90a1ede24188)
 
-use std::{collections::BTreeMap, io, rc::Rc};
+use std::{any::Any, collections::BTreeMap, io, rc::Rc};
 
 use super::{read_write::*, store::*, *};
 use crate::{
@@ -137,6 +137,12 @@
     fn properties(&self) -> &MessageProperties;
     fn recipient_table(&self) -> Option<&Rc<dyn TableContext>>;
     fn attachment_table(&self) -> Option<&Rc<dyn TableContext>>;
+    /// The concrete message, which `Attachment::read` needs for an attached one.
+    fn into_any(self: Rc<Self>) -> Rc<dyn Any>;
+    /// The attachment objects of the message, whether or not the attachment table lists them.
+    fn attachment_nodes(&self) -> Vec<NodeId>;
+    /// False for a message with no sub-node tree, which has no recipients or attachments to read.
+    fn has_sub_node_tree(&self) -> bool;
 }
 
 struct MessageInner<Pst>
@@ -148,6 +154,7 @@
     sub_nodes: MessageSubNodes<Pst>,
     recipient_table: Option<Rc<dyn TableContext>>,
     attachment_table: Option<Rc<dyn TableContext>>,
+    has_sub_node_tree: bool,
 }
 
 impl<Pst> MessageInner<Pst>
@@ -240,6 +247,8 @@
         let header = pst.header();
         let root = header.root();
 
+        let has_sub_node_tree = node.sub_node().is_some();
+
         let (properties, sub_nodes) = {
             let mut file = pst
                 .reader()
@@ -253,9 +262,7 @@
                 *root.block_btree(),
             )?;
 
-            let sub_node = node
-                .sub_node()
-                .ok_or(MessagingError::MessageSubNodeTreeNotFound)?;
+            let sub_node = node.sub_node();
 
             let mut page_cache = pst.block_cache();
             let data = node.data();
@@ -282,12 +289,17 @@
                 .collect::<io::Result<BTreeMap<_, _>>>()?;
             let properties = MessageProperties { properties };
 
-            let block = block_btree.find_entry(file, sub_node.search_key(), &mut page_cache)?;
-            let sub_nodes = SubNodeTree::<Pst>::read(file, &block)?;
-            let sub_nodes: BTreeMap<_, _> = sub_nodes
-                .entries(file, &block_btree, &mut page_cache)?
-                .map(|entry| (entry.node(), entry))
-                .collect();
+            let sub_nodes: BTreeMap<_, _> = match sub_node {
+                Some(sub_node) => {
+                    let block =
+                        block_btree.find_entry(file, sub_node.search_key(), &mut page_cache)?;
+                    SubNodeTree::<Pst>::read(file, &block)?
+                        .entries(file, &block_btree, &mut page_cache)?
+                        .map(|entry| (entry.node(), entry))
+                        .collect()
+                }
+                None => Default::default(),
+            };
 
             (properties, sub_nodes)
         };
@@ -351,6 +363,7 @@
             sub_nodes,
             recipient_table,
             attachment_table,
+            has_sub_node_tree,
         })
     }
 }
@@ -389,6 +402,23 @@
     fn attachment_table(&self) -> Option<&Rc<dyn TableContext>> {
         self.inner.attachment_table.as_ref()
     }
+
+    fn into_any(self: Rc<Self>) -> Rc<dyn Any> {
+        self
+    }
+
+    fn attachment_nodes(&self) -> Vec<NodeId> {
+        self.inner
+            .sub_nodes
+            .keys()
+            .copied()
+            .filter(|id| matches!(id.id_type(), Ok(NodeIdType::Attachment)))
+            .collect()
+    }
+
+    fn has_sub_node_tree(&self) -> bool {
+        self.inner.has_sub_node_tree
+    }
 }
 
 impl MessageReadWrite<UnicodePstFile> for UnicodeMessage {
@@ -449,6 +479,23 @@
     fn attachment_table(&self) -> Option<&Rc<dyn TableContext>> {
         self.inner.attachment_table.as_ref()
     }
+
+    fn into_any(self: Rc<Self>) -> Rc<dyn Any> {
+        self
+    }
+
+    fn attachment_nodes(&self) -> Vec<NodeId> {
+        self.inner
+            .sub_nodes
+            .keys()
+            .copied()
+            .filter(|id| matches!(id.id_type(), Ok(NodeIdType::Attachment)))
+            .collect()
+    }
+
+    fn has_sub_node_tree(&self) -> bool {
+        self.inner.has_sub_node_tree
+    }
 }
 
 impl MessageReadWrite<AnsiPstFile> for AnsiMessage {
--- a/src/messaging/named_prop.rs
+++ b/src/messaging/named_prop.rs
@@ -13,7 +13,7 @@
     crc::compute_crc,
     ltp::{
         heap::HeapNode,
-        prop_context::{GuidValue, PropertyContext, PropertyValue},
+        prop_context::{parse_property_value, GuidValue, PropertyContext, PropertyValue},
         prop_type::PropertyType,
         read_write::*,
     },
@@ -28,6 +28,13 @@
     AnsiPstFile, PstFile, PstFileLock, UnicodePstFile,
 };
 
+/// The next 16 bytes of a GUID stream. A value parser would take the whole stream.
+fn read_guid(f: &mut dyn Read) -> io::Result<PropertyValue> {
+    let mut bytes = [0; 16];
+    f.read_exact(&mut bytes)?;
+    parse_property_value(&bytes, PropertyType::Guid)
+}
+
 #[derive(Clone, Copy, PartialEq, Eq, Debug)]
 pub enum NamedPropertyId {
     Number(u32),
@@ -316,8 +323,8 @@
             PropertyValue::Binary(value) => {
                 let mut results = Vec::with_capacity(value.buffer().len() / 8);
                 let mut cursor = Cursor::new(value.buffer());
-                while let Ok(value) = NameIdEntry::read(&mut cursor) {
-                    results.push(value);
+                while cursor.position() < value.buffer().len() as u64 {
+                    results.push(NameIdEntry::read(&mut cursor)?);
                 }
                 Ok(results)
             }
@@ -339,7 +346,7 @@
                 let start = u16::from(index) as usize * 16;
                 let end = start + 16;
                 let mut cursor = Cursor::new(&value.buffer()[start..end]);
-                let entry = PropertyValue::read(&mut cursor, PropertyType::Guid)?;
+                let entry = read_guid(&mut cursor)?;
                 match entry {
                     PropertyValue::Guid(guid) => Ok(guid),
                     invalid => Err(MessagingError::InvalidNamedPropertyMapStreamGuid(
@@ -365,8 +372,8 @@
             PropertyValue::Binary(value) => {
                 let mut results = Vec::with_capacity(value.buffer().len() / 16);
                 let mut cursor = Cursor::new(value.buffer());
-                while let Ok(value) = PropertyValue::read(&mut cursor, PropertyType::Guid) {
-                    match value {
+                while cursor.position() < value.buffer().len() as u64 {
+                    match read_guid(&mut cursor)? {
                         PropertyValue::Guid(guid) => results.push(guid),
                         invalid => {
                             return Err(MessagingError::InvalidNamedPropertyMapStreamGuid(
@@ -395,8 +402,8 @@
             PropertyValue::Binary(value) => {
                 let mut results = Vec::with_capacity(value.buffer().len() / 8);
                 let mut cursor = Cursor::new(value.buffer());
-                while let Ok(value) = NameIdEntry::read(&mut cursor) {
-                    results.push(value);
+                while cursor.position() < value.buffer().len() as u64 {
+                    results.push(NameIdEntry::read(&mut cursor)?);
                 }
                 Ok(results)
             }
@@ -436,13 +443,13 @@
             PropertyValue::Binary(value) => {
                 let mut results = Vec::new();
                 let mut cursor = Cursor::new(value.buffer());
-                while let Ok(value) = StringEntry::read(&mut cursor) {
-                    let padding = ((i64::from(value.size()) + 3) / 4) * 4;
-                    results.push(value);
+                while cursor.position() < value.buffer().len() as u64 {
+                    let entry = StringEntry::read(&mut cursor)?;
+                    // Each entry, size prefix included, is padded to four bytes.
+                    let padding = i64::from((4 - entry.size() % 4) % 4);
+                    results.push(entry);
 
-                    if padding > 0 && cursor.seek(SeekFrom::Current(padding)).is_err() {
-                        break;
-                    }
+                    cursor.seek(SeekFrom::Current(padding))?;
                 }
                 Ok(results)
             }
--- a/src/ndb/block.rs
+++ b/src/ndb/block.rs
@@ -601,6 +601,14 @@
         IntermediateTreeEntryReadWrite,
     <Pst as PstFile>::DataBlock: BlockReadWrite,
 {
+    /// The total length a multi-block tree says it holds.
+    pub fn declared_size(&self) -> Option<usize> {
+        match self {
+            Self::Intermediate(block) => Some(block.header().total_size() as usize),
+            Self::Leaf(_) => None,
+        }
+    }
+
     pub fn read<R>(
         f: &mut R,
         encoding: NdbCryptMethod,
```
