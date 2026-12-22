# Modifications to outlook-pst

| | |
| --- | --- |
| Crate | `outlook-pst` 1.2.0, published on crates.io |
| Source | https://github.com/microsoft/outlook-pst-rs, path `crates/pst`, commit `1397836e73b690dbb09663f66056012fced45ff9` (from the package's `.cargo_vcs_info.json`) |
| crates.io checksum (SHA-256 of the `.crate`) | `299eace9d895cc31490927d7de779f8e8f3deb5fb6bd1e68eb192aa1da19bd47` |
| License and author | MIT, Microsoft (from the package's `Cargo.toml`) |
| Copied | `src/`, `Cargo.toml`, `README.md`, `CHANGELOG.md` |
| Used through | `[patch.crates-io]` in `tools/pst-validate/Cargo.toml` |

**The MIT license text is missing.** The published package has no LICENSE file and no copy of
the upstream one was available locally. It still needs to be added next to this file.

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

Not changed, although known: OLE objects (method 6) are still looked for among the message's
sub-nodes and so are not opened; `lookup_guid` offsets the GUID index by three (`pst-validate`
does not call it).

## Every changed line

`diff -u` against the published 1.2.0 sources:

```diff
--- a/src/ltp/prop_context.rs
+++ b/src/ltp/prop_context.rs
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
@@ -364,6 +376,8 @@
     /// `PtypNull`: None: This property is a placeholder.
     #[default]
     Null,
+    /// A property of the given type, which this reader does not know. Its value is not read.
+    Unsupported(u16),
     /// `PtypInteger16`: 2 bytes; a 16-bit integer
     Integer16(i16),
     /// `PtypInteger32`: 4 bytes; a 32-bit integer
@@ -445,6 +459,7 @@
     fn from(value: &PropertyValue) -> Self {
         match value {
             PropertyValue::Null => PropertyType::Null,
+            PropertyValue::Unsupported(_) => PropertyType::Null,
             PropertyValue::Integer16(_) => PropertyType::Integer16,
             PropertyValue::Integer32(_) => PropertyType::Integer32,
             PropertyValue::Floating32(_) => PropertyType::Floating32,
@@ -1068,6 +1083,9 @@
                 let mut cursor = Cursor::new(data);
                 PropertyValueReadWrite::read(&mut cursor, value.prop_type())
             }
+            PropertyValueRecord::Unsupported(prop_type) => {
+                Ok(PropertyValue::Unsupported(prop_type))
+            }
             small => small
                 .small_value(value.prop_type())
                 .ok_or(LtpError::InvalidSmallPropertyType(value.prop_type()).into()),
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
@@ -254,11 +262,14 @@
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
                         invalid => {
                             return Err(MessagingError::InvalidMessageObjectData(
                                 PropertyType::from(invalid),
@@ -283,9 +294,14 @@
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
@@ -293,6 +309,9 @@
                         node.sub_node(),
                         None,
                     );
+                    // read_embedded takes the file lock and the block cache itself.
+                    drop(page_cache);
+                    drop(guard);
                     let message =
                         <<Pst as PstFile>::Message as MessageReadWrite<Pst>>::read_embedded(
                             store.clone(),
--- a/src/messaging/message.rs
+++ b/src/messaging/message.rs
@@ -1,6 +1,6 @@
 //! ## [Message Objects](https://learn.microsoft.com/en-us/openspecs/office_file_formats/ms-pst/1042af37-aaa4-4edc-bffd-90a1ede24188)
 
-use std::{collections::BTreeMap, io, rc::Rc};
+use std::{any::Any, collections::BTreeMap, io, rc::Rc};
 
 use super::{read_write::*, store::*, *};
 use crate::{
@@ -137,6 +137,8 @@
     fn properties(&self) -> &MessageProperties;
     fn recipient_table(&self) -> Option<&Rc<dyn TableContext>>;
     fn attachment_table(&self) -> Option<&Rc<dyn TableContext>>;
+    /// The concrete message, which `Attachment::read` needs for an attached one.
+    fn into_any(self: Rc<Self>) -> Rc<dyn Any>;
 }
 
 struct MessageInner<Pst>
@@ -389,6 +391,10 @@
     fn attachment_table(&self) -> Option<&Rc<dyn TableContext>> {
         self.inner.attachment_table.as_ref()
     }
+
+    fn into_any(self: Rc<Self>) -> Rc<dyn Any> {
+        self
+    }
 }
 
 impl MessageReadWrite<UnicodePstFile> for UnicodeMessage {
@@ -449,6 +455,10 @@
     fn attachment_table(&self) -> Option<&Rc<dyn TableContext>> {
         self.inner.attachment_table.as_ref()
     }
+
+    fn into_any(self: Rc<Self>) -> Rc<dyn Any> {
+        self
+    }
 }
 
 impl MessageReadWrite<AnsiPstFile> for AnsiMessage {
--- a/src/messaging/named_prop.rs
+++ b/src/messaging/named_prop.rs
@@ -316,8 +316,8 @@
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
@@ -365,8 +365,8 @@
             PropertyValue::Binary(value) => {
                 let mut results = Vec::with_capacity(value.buffer().len() / 16);
                 let mut cursor = Cursor::new(value.buffer());
-                while let Ok(value) = PropertyValue::read(&mut cursor, PropertyType::Guid) {
-                    match value {
+                while cursor.position() < value.buffer().len() as u64 {
+                    match PropertyValue::read(&mut cursor, PropertyType::Guid)? {
                         PropertyValue::Guid(guid) => results.push(guid),
                         invalid => {
                             return Err(MessagingError::InvalidNamedPropertyMapStreamGuid(
@@ -395,8 +395,8 @@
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
@@ -436,13 +436,13 @@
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
```
