#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
PAS 作者列表迁移工具 —— FPBD 的 *.bytes → PAS 的 Authors.json

背景
----
FPBD 把作者 ID 存成无头部的二进制文件（小端 uint32 数组），
PAS 用 JSON 数组存储作者，以便附加 priority 等字段。
这个脚本只做这一件事：把二进制作者列表转换成 Authors.json。

作者 ID 列表在 FPBD 的 Config.json 中由 `autoloaduserslist` 指定，
通常是 `PixivUsersUpdateList.bytes` 之类的文件。

用法
----
1) 拖拽（推荐）
   把 .bytes 文件直接拖到本脚本上（或拖到 python.exe 上）。

2) 命令行
   python migrate_authors.py "D:\\FPBD\\PixivUsersUpdateList.bytes"
   python migrate_authors.py input.bytes -o "D:\\PAS\\Authors.json"

3) 不带参数运行
   会提示你输入/拖入文件路径。

产出
----
    Authors.json（与输入文件同目录，或 -o 指定）

不做的事
--------
    - 不读取、不转换 Config.json（cookie / 保存路径请手动填写到 Settings.json）
    - 不处理 DownloadedIllusts.bytes / DownloadedNovels.bytes（PAS 直接复用原格式）
    - 不改动任何已下载的作品文件
"""

from __future__ import annotations

import argparse
import json
import os
import struct
import sys
import time
from pathlib import Path

BANNER = r"""
  ____   _    ____
 |  _ \ / \  / ___|   PixivArtworkSync
 | |_) / _ \ \___ \   作者列表迁移：bytes -> Authors.json
 |  __/ ___ \ ___) |
 |_|  /_/   \_\____/
"""


def say(level: str, message: str) -> None:
    print(f"[{level:<5}] {message}")


def pause_if_interactive() -> None:
    try:
        if sys.stdin and sys.stdin.isatty():
            input("\n按 Enter 退出…")
    except Exception:  # noqa: BLE001
        pass


def read_uint32_ids(path: Path) -> list[int]:
    """FPBD 格式：无头部、小端 uint32 数组。"""
    raw = path.read_bytes()
    if not raw:
        return []

    remainder = len(raw) % 4
    if remainder:
        say("WARN", f"文件长度 {len(raw)} 不是 4 的倍数，忽略末尾 {remainder} 字节")

    count = len(raw) // 4
    return list(struct.unpack("<" + "I" * count, raw[: count * 4]))


def build_authors(ids: list[int]) -> tuple[list[dict], int, int]:
    """生成 Authors.json 内容；返回 (列表, 去重数量, 非法数量)。"""
    stamp = int(time.time() * 1000)
    seen: set[int] = set()
    authors: list[dict] = []
    invalid = 0
    duplicated = 0

    for uid in ids:
        if uid == 0:
            invalid += 1
            continue
        if uid in seen:
            duplicated += 1
            continue
        seen.add(uid)
        authors.append({
            "userId": uid,
            "name": None,
            "priority": 0,
            "enabled": True,
            "novelsEnabled": None,
            "addedAtMs": stamp,
            "note": "migrated from FPBD",
        })

    authors.sort(key=lambda item: item["userId"])
    return authors, duplicated, invalid


def write_authors(path: Path, authors: list[dict]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)

    if path.exists():
        stamp = time.strftime("%Y%m%d-%H%M%S")
        backup = path.with_name(path.name + f".bak-{stamp}")
        path.replace(backup)
        say("BACKUP", str(backup))

    tmp = path.with_name(path.name + ".tmp")
    with tmp.open("w", encoding="utf-8", newline="\n") as fh:
        json.dump(authors, fh, ensure_ascii=False, indent=2)
        fh.write("\n")
    os.replace(tmp, path)


def prompt_path() -> Path | None:
    try:
        raw = input("把 FPBD 的作者 .bytes 文件拖到这里后回车：").strip().strip('"').strip("'")
    except EOFError:
        return None
    if not raw:
        return None
    return Path(raw).expanduser().resolve()


def main(argv: list[str]) -> int:
    print(BANNER)

    parser = argparse.ArgumentParser(description="FPBD 作者 .bytes -> PAS Authors.json")
    parser.add_argument("input", nargs="?", help="FPBD 的作者列表 .bytes 文件")
    parser.add_argument("-o", "--output", help="输出路径（默认与输入同目录的 Authors.json）")
    parser.add_argument("--dry-run", action="store_true", help="只预览，不写文件")
    args = parser.parse_args(argv)

    source = Path(args.input).expanduser().resolve() if args.input else prompt_path()
    if source is None:
        say("ERROR", "未提供输入文件。")
        pause_if_interactive()
        return 2

    if not source.is_file():
        say("ERROR", f"文件不存在：{source}")
        pause_if_interactive()
        return 2

    say("INFO", f"输入：{source}")

    ids = read_uint32_ids(source)
    authors, duplicated, invalid = build_authors(ids)

    say("INFO", f"读取 {len(ids)} 条记录：有效 {len(authors)}，重复 {duplicated}，无效 {invalid}")

    if not authors:
        say("WARN", "没有可写入的作者。")

    target = Path(args.output).expanduser().resolve() if args.output else source.with_name("Authors.json")
    say("INFO", f"输出：{target}")

    if args.dry_run:
        print(json.dumps(authors[:10], ensure_ascii=False, indent=2))
        if len(authors) > 10:
            print(f"... 其余 {len(authors) - 10} 条省略")
        say("DRY", "未写入文件。")
        pause_if_interactive()
        return 0

    write_authors(target, authors)
    say("OK", f"已写入 {len(authors)} 位作者")

    print()
    print("下一步：把 Authors.json 放到 PAS 程序目录（或 Settings.json 的 authorListPath 指向的位置）。")
    print("cookie / saveBasePath 等配置请手动填写到 Settings.json。")

    pause_if_interactive()
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except KeyboardInterrupt:
        say("ABORT", "已取消。")
        sys.exit(130)
