"""Check an isolated two-request audit log without fetching any metadata."""
import hashlib
import re
import sys
from pathlib import Path


def check(text):
    sizes = re.findall(r"^Stock metadata page ([12]): (\d+) bytes$", text, re.M)
    pages = re.findall(r"^Stock paging offset=(\d+) count=(\d+) total=(\d+) missingEnglish=(\d+) projected=(\d+)$", text, re.M)
    orders = re.findall(r"^Stock order (.+)$", text, re.M)
    if len(sizes) != 2 or len(pages) != 2 or len(orders) != 2:
        raise ValueError("Expected exactly two broker observations")
    seen = set()
    total = int(pages[0][2])
    for i, (size, page, order) in enumerate(zip(sizes, pages, orders, strict=True)):
        offset, count, available, missing, projected = map(int, page)
        ids = order.split(",")
        if (int(size[0]) != i + 1 or not 0 < int(size[1]) <= 131072 or offset != 20 * i or
                available != total or total <= 20 or count != min(20, total - offset) or
                len(ids) != count or len(set(ids)) != count or seen.intersection(ids) or
                any(not re.fullmatch("[0-9A-F]{64}", value) for value in ids)):
            raise ValueError("Inconsistent, incomplete or overlapping broker pages")
        seen.update(ids)
        print(f"offset={offset} count={count} bytes={size[1]} projected={projected} "
              f"missingEnglish={missing} order={hashlib.sha256(order.encode()).hexdigest()}")
    print(f"{len(seen)} distinct broker IDs. Worker and UI order remain unverified.")


if __name__ == "__main__":
    check(Path(sys.argv[1]).read_text(encoding="utf-8"))
