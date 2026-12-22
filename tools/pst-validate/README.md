# pst-validate (developer/test tool — not shipped in releases)

An **independent** PST reader used only to validate ContinuMail Converter output in tests.
It opens a `.pst` with Microsoft's MIT-licensed [`outlook-pst`](https://crates.io/crates/outlook-pst)
crate (a clean-room MS-PST implementation, distinct from the converter's vendored writer/reader),
walks the folder tree, and prints one JSON object with per-folder message counts — or an error.

- This tool's **own source is GPL-3.0-or-later** (ContinuMail project code); it merely **depends on**
  the MIT `outlook-pst` crate. MIT is permissive, so there is no license conflict.
- **Not** part of the ContinuMail Converter product. Not linked into the engine, CLI, or desktop app.
- **Not** included in product **release artifacts** (the source lives in the repo; it is just never
  packaged/shipped).
- The MIT `outlook-pst` dependency is acknowledged in the repo `NOTICE`. It is vendored in
  `vendor/outlook-pst` with local fixes, listed in `vendor/outlook-pst-MODIFICATIONS.md`.

## Build / test (reproducible)

    cargo build --locked --release
    cargo test  --locked

## Use

    pst-validate <path-to.pst>

Prints one JSON object to stdout. Exit code 0 only when the file opened cleanly with no errors.

For each reported folder, the reader counts contents table rows, verifies that each ID
resolves through the index to the same row, and compares the total with the declared
folder count. These checks do not verify bodies or attachment bytes.

## Dump

    pst-validate --dump <path-to.pst>

Prints one JSON object with every message property the reader can see:

    {"schemaVersion":1,"opened":true,"unverified":0,"errors":[],"associatedMessages":[],
     "messages":[{"folder":["Inbox"],"class":"IPM.Note","props":{"0x0037":"..."},
       "recipients":[{"type":1,"name":"","address":"","props":{}}],
       "attachments":[{"method":1,"props":{},"size":4,"sha256":"...","message":null}]}]}

- Property keys are `0x` and four uppercase hex digits. A named property is
  `{guid}:name`, braces included and GUID in lowercase; a numeric one is
  `{00062008-0000-0000-c000-000000000046}:0x8510`.
- Strings are raw text (a subject keeps its `\u0001` prefix marker). Times are FILETIME
  integers as strings. Numbers and booleans are JSON values. Binaries are
  `{"size":n,"sha256":"..."}`; PidTagHtml (`0x1013`) on a message also has `base64`.
- An attached message (method 5) is under `message`, in the same shape, and its
  attachment property `0x3701` is `{"object":{"size":n}}`.
  A stored error code is `{"errorCode":n}`.
- `null` is what the reader returns for a string or binary stored with no data, and for a
  missing `class`, recipient field, or attachment `size` and `sha256`.
- `recipients[].address` is `0x3003`, or `0x39FE` when that is absent; `props` has every
  column of the row.
- `associatedMessages` holds the hidden (folder associated) items, in the same shape.
- Anything unreadable is `{"error":"..."}` or has an `error` field, and is counted in
  `unverified`. Problems that belong to no single value are in `errors`, also counted.
- Exit code 1 only when the file cannot be opened (`opened` is false). With `unverified`
  above zero it still exits 0: the consumer judges.

The test against real converter output needs `MAIL2PST_CLI` (the built
`continumail-convert`). Without it that test is skipped, or fails when
`MAIL2PST_FIDELITY_REQUIRED=1`.

## Known limitations

- **A message without a sub-node tree cannot be opened**, so none of its properties are
  dumped. It has an `error` and, from the folder's table row, its `class`. Converter output
  has such items: the hidden `IPM.Configuration.CategoryList` in Calendar (in
  `associatedMessages`), and any message with neither recipients nor attachments.
- **A property of a type the reader does not know** (for example PtypServerId, 0x00FB) is
  an `error` naming the type; its value is not read. In a recipient, attachment or folder
  table, such a column makes the whole table unreadable.
- **OLE object attachments (method 6) cannot be opened**: the attachment has `method` and
  `error` only.
- An unreadable associated contents table looks like an empty one, so its hidden items are
  missing from `associatedMessages` without an error.
- **A string with an embedded NUL ends there**, and an odd trailing byte of a Unicode
  string is dropped, both inside the crate.
- 8-bit strings outside ASCII are reported as errors: the dump does not decode code pages.
- The crate loads each attachment whole, so memory use grows with the largest one.

- An unavailable contents table is accepted only for a folder declaring zero messages.
  The library cannot distinguish an absent table from an unreadable one.

- **Corrupt hierarchy table is read as a leaf (bounded by `outlook-pst`).** The crate's public
  `Folder::hierarchy_table()` returns `Option` and collapses both "no hierarchy table" and "hierarchy
  table present but unreadable" into `None` (its internal `read_table(..).ok()?` discards the read
  error). There is no `Result`-returning table accessor, so this tool cannot distinguish a corrupt
  subfolder table from a genuine leaf: in the corrupt case the subtree is silently omitted rather than
  reported as an error. This is a dev-tool-only false-negative and does not affect validation of the
  well-formed, from-scratch PSTs the converter writes (which this tool is used on). A real fix requires
  an upstream crate change exposing the read error; revisit if `outlook-pst` adds a fallible table
  accessor.
