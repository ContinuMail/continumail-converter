# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Changes values inside a PST, from the text of [MS-PST] and without the converter's code. Block sizes stay as they are.

This makes what a user does in Outlook to converted mail, and what a mail looks like that Outlook made itself: with other
values, and without the ones that only the converter writes.
"""

import re
import struct
import zlib
from pathlib import Path


def tables():
    """The table of NDB_CRYPT_PERMUTE ([MS-PST] 5.1) is a constant of the format. It is taken from the file that lists it, and proved below."""
    text = (Path(__file__).resolve().parents[2] / "vendor/PSTFileFormat/NodeDatabse/PSTEncryptionUtils.cs").read_text("utf-8-sig")
    numbers = [int(n, 0) for n in re.findall(r"\b(?:0x[0-9A-Fa-f]+|\d+)\b", text[text.index("mpbbCrypt"):text.index("};")].split("{", 1)[1])]
    assert len(numbers) == 768 and all(numbers[512 + numbers[i]] == i for i in range(256)), "this is not the table of the format"
    return bytes(numbers[:256]), bytes(numbers[512:])


ENCODE, DECODE = tables()


def crc(data):
    """[MS-PST] 5.3: the usual CRC-32, with zero before and nothing turned round at the end."""
    return zlib.crc32(data, 0xFFFFFFFF) ^ 0xFFFFFFFF


class Pst:
    def __init__(self, path):
        self.path = Path(path)
        self.data = bytearray(self.path.read_bytes())
        assert self.data[:4] == b"!BDN" and self.data[513] == 1, "not a Unicode PST with the usual coding"
        self.blocks, self.nodes = {}, {}
        self.page(self.u64(240), True)
        self.page(self.u64(224), False)

    def u64(self, at):
        return struct.unpack_from("<Q", self.data, at)[0]

    def page(self, at, blocks):
        assert crc(bytes(self.data[at:at + 496])) == struct.unpack_from("<I", self.data, at + 500)[0], "the checksum of a page is not the one of the format"
        count, _, size, level = self.data[at + 488:at + 492]
        for entry in range(at, at + count * size, size):
            if level:
                self.page(self.u64(entry + 16), blocks)
            elif blocks:
                self.blocks[self.u64(entry) & ~1] = (self.u64(entry + 8), struct.unpack_from("<H", self.data, entry + 16)[0])
            else:
                self.nodes[self.u64(entry) & 0xFFFFFFFF] = (self.u64(entry + 8), self.u64(entry + 16))

    def read(self, block):
        at, size = self.blocks[block & ~1]
        data = bytes(self.data[at:at + size])
        return data if block & 2 else data.translate(DECODE)

    def write(self, block, data):
        at, size = self.blocks[block & ~1]
        assert len(data) == size
        data = data if block & 2 else data.translate(ENCODE)
        self.data[at:at + size] = data
        struct.pack_into("<I", self.data, at + (size + 16 + 63) // 64 * 64 - 12, crc(data))

    def leaves(self, block):
        """The blocks with data below this one, in order."""
        if not block:
            return []
        if not block & 2:
            return [block]
        data = self.read(block)
        return [leaf for i in range(struct.unpack_from("<H", data, 2)[0]) for leaf in self.leaves(struct.unpack_from("<Q", data, 8 + 8 * i)[0])]

    def subnodes(self, block):
        if not block:
            return {}
        data, found = self.read(block), {}
        for i in range(struct.unpack_from("<H", data, 2)[0]):
            if data[1] == 0:
                node, content, below = struct.unpack_from("<QQQ", data, 8 + 24 * i)
                found[node & 0xFFFFFFFF] = (content, below)
            else:
                found.update(self.subnodes(struct.unpack_from("<Q", data, 16 + 16 * i)[0]))
        return found

    def messages(self):
        return [Properties(self, *self.nodes[n]) for n in sorted(self.nodes) if n & 0x1F == 4]

    def save(self, path):
        Path(path).write_bytes(self.data)


class Properties:
    """The properties of a message or a file: a heap with a tree of records ([MS-PST] 2.3)."""

    def __init__(self, pst, content, below):
        self.pst, self.below = pst, pst.subnodes(below)
        self.pages = pst.leaves(content)
        self.records = {}
        root = self.heap(struct.unpack_from("<I", pst.read(self.pages[0]), 4)[0])
        kind, key, size, level, top = struct.unpack("<BBBBI", self.bytes(*root))
        assert (kind, key, size) == (0xB5, 2, 6)
        self.walk(top, level)

    def heap(self, hid):
        """(block, first byte, end) of an entry of the heap."""
        block, number = self.pages[hid >> 16], (hid >> 5) & 0x7FF
        data = self.pst.read(block)
        place = struct.unpack_from("<H", data)[0] + 4 + 2 * (number - 1)
        return (block, *struct.unpack_from("<HH", data, place))

    def bytes(self, block, start, end):
        return self.pst.read(block)[start:end]

    def walk(self, hid, level):
        if not hid:
            return
        block, start, end = self.heap(hid)
        data = self.pst.read(block)
        for at in range(start, end, 6 if level else 8):
            if level:
                self.walk(struct.unpack_from("<I", data, at + 2)[0], level - 1)
            else:
                self.records[struct.unpack_from("<H", data, at)[0]] = (block, at)

    def record(self, tag):
        block, at = self.records[tag]
        return struct.unpack_from("<HHI", self.pst.read(block), at)

    def patch(self, block, at, new):
        data = self.pst.read(block)
        self.pst.write(block, data[:at] + new + data[at + len(new):])

    def number(self, tag, new):
        """A value of four bytes or fewer."""
        block, at = self.records[tag]
        self.patch(block, at + 4, struct.pack("<I", new & 0xFFFFFFFF))

    def content(self, tag, new=None):
        """The bytes of a longer value. New ones must be as many."""
        value = self.record(tag)[2]
        if value & 0x1F == 0:
            places = [self.heap(value)] if value else []
        else:
            places = [(b, 0, self.pst.blocks[b & ~1][1]) for b in self.pst.leaves(self.below[value][0])]
        if new is not None:
            assert len(new) == sum(end - start for _, start, end in places)
            for block, start, end in places:
                self.patch(block, start, new[:end - start])
                new = new[end - start:]
        return b"".join(self.bytes(*p) for p in places)

    def drop(self, tag):
        """The property gets the number before it, or after it, if that is free. The order of the records stays right, and nobody asks for that number."""
        block, at = self.records[tag]
        for other in (tag + 1, tag - 1):
            if other not in self.records and not (other == tag + 1 and any(tag < t <= other for t in self.records)):
                self.patch(block, at, struct.pack("<H", other))
                self.records[other] = self.records.pop(tag)
                return
        raise ValueError("no free number")

    def files(self):
        """The attached files and mails, in the order of their table."""
        return [Properties(self.pst, *self.below[n]) for n in sorted(self.below) if n & 0x1F == 5]
