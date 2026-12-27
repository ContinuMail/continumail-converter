# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
"""Says which bytes of a Unicode PST belong to something, without the converter's own code ([MS-PST] 2.2.2).

What nothing points to can still be read by somebody who looks into the file: text that was edited or deleted.
"""
import struct
import sys

PAGE = 512
# First offset and distance of the pages that every PST has at fixed places: AMap, PMap, FMap, FPMap. Then the density list.
FIXED = ((0x4400, 253952), (0x4600, 2031616), (0x1F04800, 125960192), (0x7C004800, 8061452288))
FIRST = 0x4400  # before it are the header and the density list


class Damaged(Exception):
    pass


def _tree(data, offset, leaf):
    """The leaf entries of a B-tree of pages, and the places of its pages."""
    entries, pages, todo = [], [], [offset]
    while todo:
        at = todo.pop()
        page = data[at:at + PAGE]
        if len(page) < PAGE or page[496] != leaf or page[497] != leaf:
            raise Damaged(f"no page of the tree at {at:#x}")
        pages.append(at)
        count, _, size, level = page[488:492]
        for i in range(count):
            entry = page[i * size:(i + 1) * size]
            if level:
                todo.append(struct.unpack_from("<Q", entry, 16)[0])
            else:
                entries.append(entry)
    return entries, pages


def layout(data):
    if data[:4] != b"!BDN" or struct.unpack_from("<H", data, 10)[0] < 23:
        raise Damaged("no Unicode PST")
    nodes, node_pages = _tree(data, struct.unpack_from("<Q", data, 180 + 36 + 8)[0], 0x81)
    blocks, block_pages = _tree(data, struct.unpack_from("<Q", data, 180 + 52 + 8)[0], 0x80)
    table = {}
    for entry in blocks:
        bid, at, size, count = struct.unpack_from("<QQHH", entry)
        table[bid & ~1] = (at, size, count)
    return [struct.unpack_from("<QQQI", e) for e in nodes], table, node_pages + block_pages


def used(data):
    """Every range (start, end) that something points to, in order. The space after a block's content is not one."""
    nodes, table, pages = layout(data)
    ranges = [(0, FIRST)] + [(p, p + PAGE) for p in pages]
    for first, step in FIXED:
        ranges += [(p, p + PAGE) for p in range(first, len(data), step)]
    for at, size, _ in table.values():
        whole = (size + 16 + 63) // 64 * 64
        ranges += [(at, at + size), (at + whole - 16, at + whole)]
    return sorted(ranges)


def leftovers(data):
    """Ranges that nothing points to and that are not empty."""
    found, end = [], 0
    for start, stop in used(data) + [(len(data), len(data))]:
        if start > end and data[end:start].strip(b"\0"):
            found.append((end, start))
        end = max(end, stop)
    return found


def references(data):
    """How often something points to each block that a node leads to."""
    nodes, table, _ = layout(data)
    seen, todo = {}, [b for _, body, sub, _ in nodes for b in (body, sub) if b]
    while todo:
        bid = todo.pop() & ~1
        seen[bid] = seen.get(bid, 0) + 1
        if seen[bid] > 1 or bid not in table:
            continue
        if not bid & 2:
            continue
        at, size, _ = table[bid]
        kind, level, count = struct.unpack_from("<BBH", data, at)
        if kind == 1:
            todo += struct.unpack_from(f"<{count}Q", data, at + 8)
        elif kind == 2 and level:
            todo += [struct.unpack_from("<QQ", data, at + 8 + 16 * i)[1] for i in range(count)]
        elif kind == 2:
            for i in range(count):
                todo += [b for b in struct.unpack_from("<QQQ", data, at + 8 + 24 * i)[1:] if b]
    return seen


def unreachable(data):
    """Blocks in the table that no node leads to."""
    table, seen = layout(data)[1], references(data)
    return {bid: table[bid] for bid in table if bid not in seen}


def miscounted(data):
    """Blocks that are missing, or whose count is not one more than what points to them."""
    table = layout(data)[1]
    return [bid for bid, count in references(data).items() if bid not in table or table[bid][2] != count + 1]


if __name__ == "__main__":
    for path in sys.argv[1:]:
        content = open(path, "rb").read()
        nodes, table, _ = layout(content)
        rest, lost = leftovers(content), unreachable(content)
        print(path.replace("\\", "/").split("/")[-1], len(content), "bytes,", len(nodes), "nodes,", len(table), "blocks,", sum(b - a for a, b in rest),
              "bytes in", len(rest), "ranges that nothing points to,", len(lost), "blocks without a node, by count", sorted({c for *_, c in lost.values()}),
              "| count 1 or less:", sum(c <= 1 for *_, c in table.values()))
