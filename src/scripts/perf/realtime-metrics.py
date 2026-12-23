#!/usr/bin/env python3
"""实时语音指标聚合：解析日志里逐轮打点的 realtime_turn，给出延迟基线与判停计数。

用法:
  python3 src/scripts/perf/realtime-metrics.py                       # 读 ~/.uiharu/Logs
  python3 src/scripts/perf/realtime-metrics.py --logs /tmp/uiharu-scratch/Logs
  python3 src/scripts/perf/realtime-metrics.py --logs ~/.uiharu/Logs/Log.4.txt
  python3 src/scripts/perf/realtime-metrics.py --since "2026-12-23 10:00" --until "2026-12-23 11:00"
  python3 src/scripts/perf/realtime-metrics.py --json
  UIHARU_HOME=/tmp/uiharu-scratch python3 src/scripts/perf/realtime-metrics.py

解析两类行（空格分隔 key=value，前缀容忍 realtime_turn / realtime_turn_end / realtime turn_end）:
  realtime_turn gen=1 commit_wait_ms=800 asr_final_ms=875 asr_fallback_ms=875 ttft_ms=7141
                tts_first_packet_ms=9562 bargein_detect_ms=-1 bargein_to_silence_ms=-1 premature_commit=False
  realtime turn_end gen=... action=... reason=... wait_ms=... sem_complete=... sem_prob=...

统计口径:
  - 延迟指标: commit_wait_ms / asr_final_ms / asr_fallback_ms / ttft_ms / tts_first_packet_ms /
    bargein_detect_ms / bargein_to_silence_ms。负值（-1 = 未发生）与缺失字段不计入分位，
    归到「未发生」列单独计数。
  - 分位用 nearest-rank：P50/P90 取排序后第 ceil(p/100 * n) 个样本。
  - premature_commit=True 的比例按带该字段的轮次算。
  - turn_end 行按 action、reason 分别计数；行还不存在时输出 0，不报错。

时间过滤:
  --since/--until 按日志头行 `[YYYY-MM-DD HH:MM:SS][Level][Category]` 的时间戳过滤，
  支持 `YYYY-MM-DD`、`YYYY-MM-DD HH:MM`、`YYYY-MM-DD HH:MM:SS`（可用 T 代替空格）。
  只给日期时 since 取 00:00:00、until 取 23:59:59。没有时间戳的头（文件开头孤行）在启用过滤时跳过。

退出码:
  0  找到并解析到至少一轮 realtime_turn（或 turn_end）样本
  2  日志目录/文件不存在、目录里没有 Log*.txt、或过滤后没有任何匹配样本（会给出提示）
  依赖: 只用标准库。
"""

import argparse
import glob
import json
import math
import os
import re
import sys
import unicodedata
from datetime import datetime

METRICS = (
    "commit_wait_ms",
    "asr_final_ms",
    "asr_fallback_ms",
    "ttft_ms",
    "tts_first_packet_ms",
    "bargein_detect_ms",
    "bargein_to_silence_ms",
)

HEADER_RE = re.compile(r"^\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]\[[^\]]+\]\[[^\]]+\]")
REALTIME_RE = re.compile(r"(?<![A-Za-z0-9_])realtime[ _]turn(?P<end>_end)?\s+(?P<rest>.*)$")
LOG_NAME_RE = re.compile(r"^Log(?:\.(\d+))?\.txt$")


# ---------- 日志定位 ----------

def default_logs_dir():
    home = os.environ.get("UIHARU_HOME")
    if home:
        return os.path.join(home, "Logs")
    return os.path.join(os.path.expanduser("~"), ".uiharu", "Logs")


def log_files(path):
    """返回 (日志文件列表「旧 -> 新」, 实际目录或文件)。path 可为目录或单个文件。"""
    path = os.path.abspath(os.path.expanduser(path))
    if os.path.isfile(path):
        return [path], path
    if not os.path.isdir(path):
        return None, path
    found = []
    for candidate in glob.glob(os.path.join(path, "Log*.txt")):
        name = os.path.basename(candidate)
        m = LOG_NAME_RE.match(name)
        if not m:
            continue
        # 轮转口径同 cache-audit：裸名最新，.N 越大越旧；读的时候旧 -> 新
        found.append((int(m.group(1)) if m.group(1) else 0, candidate))
    found.sort(key=lambda x: -x[0])
    return [p for _, p in found], path


# ---------- 时间过滤 ----------

def parse_ts(text, end_of_day):
    value = text.strip().replace("T", " ")
    for fmt in ("%Y-%m-%d %H:%M:%S", "%Y-%m-%d %H:%M", "%Y-%m-%d"):
        try:
            dt = datetime.strptime(value, fmt)
        except ValueError:
            continue
        if fmt == "%Y-%m-%d" and end_of_day:
            dt = dt.replace(hour=23, minute=59, second=59)
        return dt
    raise argparse.ArgumentTypeError(f"无法解析时间: {text!r}（示例: 2026-12-23 或 '2026-12-23 10:30'）")


# ---------- 解析 ----------

def parse_fields(rest):
    fields = {}
    for token in rest.split():
        if "=" not in token:
            continue
        key, value = token.split("=", 1)
        if key:
            fields[key] = value
    return fields


def to_number(value):
    try:
        return float(value)
    except (TypeError, ValueError):
        return None


def to_bool(value):
    if value is None:
        return None
    lowered = value.strip().lower()
    if lowered == "true":
        return True
    if lowered == "false":
        return False
    return None


def parse_logs(files, since, until):
    """扫描日志，返回 (turns, turn_ends, stats)。turns: [{metric: float, premature: bool|None}]"""
    turns = []
    turn_ends = []
    stats = {"malformed": 0, "filtered": 0, "lines": 0}
    for path in files:
        current_ts = None
        with open(path, encoding="utf-8", errors="replace") as f:
            for raw in f:
                line = raw.rstrip("\r\n")
                header = HEADER_RE.match(line)
                if header:
                    try:
                        current_ts = datetime.strptime(header.group(1), "%Y-%m-%d %H:%M:%S")
                    except ValueError:
                        current_ts = None
                marker = REALTIME_RE.search(line)
                if not marker:
                    continue
                stats["lines"] += 1
                if since or until:
                    if current_ts is None or (since and current_ts < since) or (until and current_ts > until):
                        stats["filtered"] += 1
                        continue
                rest = marker.group("rest")
                is_end = bool(marker.group("end"))
                if not is_end and rest.startswith("end "):
                    is_end = True
                    rest = rest[4:]
                fields = parse_fields(rest)
                if not fields:
                    stats["malformed"] += 1
                    continue
                if is_end or "action" in fields or "reason" in fields:
                    turn_ends.append(fields)
                    continue
                turn = {"premature": to_bool(fields.get("premature_commit"))}
                found_any = False
                for name in METRICS:
                    value = to_number(fields.get(name))
                    if value is not None:
                        turn[name] = value
                        found_any = True
                if not found_any:
                    stats["malformed"] += 1
                    continue
                turns.append(turn)
    return turns, turn_ends, stats


# ---------- 统计 ----------

def percentile(sorted_values, p):
    """nearest-rank：排序后第 ceil(p/100 * n) 个样本（1 起）。"""
    if not sorted_values:
        return None
    rank = int(math.ceil(p / 100.0 * len(sorted_values)))
    rank = min(max(rank, 1), len(sorted_values))
    return sorted_values[rank - 1]


def summarize_metric(turns, name):
    values = []
    not_occurred = 0
    for turn in turns:
        value = turn.get(name)
        if value is None or value < 0:
            not_occurred += 1
        else:
            values.append(value)
    values.sort()
    if not values:
        return {"n": 0, "not_occurred": not_occurred, "p50": None, "p90": None, "max": None, "mean": None}
    return {
        "n": len(values),
        "not_occurred": not_occurred,
        "p50": round(percentile(values, 50), 1),
        "p90": round(percentile(values, 90), 1),
        "max": round(values[-1], 1),
        "mean": round(sum(values) / len(values), 1),
    }


def count_by(turn_ends, key):
    counts = {}
    for fields in turn_ends:
        value = fields.get(key)
        if value:
            counts[value] = counts.get(value, 0) + 1
    return dict(sorted(counts.items(), key=lambda kv: (-kv[1], kv[0])))


def build_report(source, files, turns, turn_ends, stats, since_text, until_text):
    metrics = {name: summarize_metric(turns, name) for name in METRICS}
    premature_true = sum(1 for t in turns if t.get("premature") is True)
    premature_false = sum(1 for t in turns if t.get("premature") is False)
    premature_total = premature_true + premature_false
    return {
        "source": source,
        "files": [os.path.basename(p) for p in files],
        "since": since_text,
        "until": until_text,
        "samples": len(turns),
        "turn_end_total": len(turn_ends),
        "malformed_lines": stats["malformed"],
        "filtered_lines": stats["filtered"],
        "metrics": metrics,
        "premature_commit": {
            "true": premature_true,
            "false": premature_false,
            "total": premature_total,
            "rate": round(premature_true / premature_total, 3) if premature_total else None,
        },
        "turn_end": {
            "total": len(turn_ends),
            "by_action": count_by(turn_ends, "action"),
            "by_reason": count_by(turn_ends, "reason"),
        },
    }


# ---------- 输出 ----------

def display_width(text):
    return sum(2 if unicodedata.east_asian_width(ch) in ("W", "F") else 1 for ch in text)


def pad(text, width, right=False):
    gap = max(width - display_width(text), 0)
    return (" " * gap + text) if right else (text + " " * gap)


def fmt_num(value):
    if value is None:
        return "-"
    return str(int(value)) if float(value).is_integer() else f"{value:.1f}"


def render_table(rows):
    widths = [max(display_width(str(row[i])) for row in rows) for i in range(len(rows[0]))]
    lines = []
    for index, row in enumerate(rows):
        cells = [pad(str(cell), widths[i], right=(i > 0)) for i, cell in enumerate(row)]
        lines.append("  ".join(cells).rstrip())
        if index == 0:
            lines.append("  ".join("-" * width for width in widths))
    return "\n".join(lines)


def render_text(report):
    out = []
    out.append(f"日志: {report['source']}（{len(report['files'])} 个文件，{report['samples']} 轮样本）")
    if report["since"] or report["until"]:
        out.append(f"时间过滤: since={report['since'] or '-'} until={report['until'] or '-'}（过滤掉 {report['filtered_lines']} 行）")
    if report["malformed_lines"]:
        out.append(f"忽略无法解析的 realtime 行: {report['malformed_lines']} 行")
    out.append("")
    out.append("延迟基线（毫秒；负数/缺失 = 未发生，不计入分位；P50/P90 为 nearest-rank）")
    rows = [["指标", "n", "P50", "P90", "max", "mean", "未发生"]]
    for name in METRICS:
        m = report["metrics"][name]
        rows.append([
            name,
            str(m["n"]),
            fmt_num(m["p50"]),
            fmt_num(m["p90"]),
            fmt_num(m["max"]),
            fmt_num(m["mean"]),
            str(m["not_occurred"]),
        ])
    out.append(render_table(rows))
    out.append("")
    premature = report["premature_commit"]
    if premature["total"]:
        out.append(f"过早提交 premature_commit=True: {premature['true']}/{premature['total']} "
                   f"({premature['rate'] * 100:.1f}%)")
    else:
        out.append("过早提交 premature_commit=True: 0/0（无样本）")
    out.append("")
    turn_end = report["turn_end"]
    if turn_end["total"]:
        out.append(f"判停事件 turn_end: {turn_end['total']} 条")
        for title, key in (("action", "by_action"), ("reason", "by_reason")):
            items = turn_end[key]
            body = "、".join(f"{k}={v}" for k, v in items.items()) if items else "（无）"
            out.append(f"  {title}: {body}")
    else:
        out.append("判停事件 turn_end: 0 条（日志里暂无 realtime turn_end 行）")
    return "\n".join(out)


def empty_report(source, files, since_text, until_text):
    return build_report(source, files, [], [], {"malformed": 0, "filtered": 0}, since_text, until_text)


def main():
    parser = argparse.ArgumentParser(
        description="聚合日志里的 realtime_turn 延迟指标与 turn_end 判停计数",
        epilog="退出码: 0 = 有样本；2 = 日志不存在、无 Log*.txt 或无匹配样本（非零即无数据）。",
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument("--logs", default=default_logs_dir(),
                        help="日志目录或单个日志文件；默认 $UIHARU_HOME/Logs 或 ~/.uiharu/Logs")
    parser.add_argument("--json", action="store_true", help="输出机器可读 JSON")
    parser.add_argument("--since", type=lambda s: parse_ts(s, False), default=None,
                        help="起始时间（含），如 2026-12-23 或 '2026-12-23 10:30'；按日志头行时间戳过滤")
    parser.add_argument("--until", type=lambda s: parse_ts(s, True), default=None,
                        help="结束时间（含），只给日期时含当天 23:59:59")
    args = parser.parse_args()
    since_text = args.since.strftime("%Y-%m-%d %H:%M:%S") if args.since else None
    until_text = args.until.strftime("%Y-%m-%d %H:%M:%S") if args.until else None

    files, resolved = log_files(args.logs)
    if files is None:
        message = f"日志目录或文件不存在: {resolved}"
        print(message, file=sys.stderr)
        if args.json:
            print(json.dumps(empty_report(resolved, [], since_text, until_text), ensure_ascii=False, indent=2))
        return 2
    if not files:
        message = f"目录里没有 Log*.txt: {resolved}"
        print(message, file=sys.stderr)
        if args.json:
            print(json.dumps(empty_report(resolved, [], since_text, until_text), ensure_ascii=False, indent=2))
        return 2

    turns, turn_ends, stats = parse_logs(files, args.since, args.until)
    report = build_report(resolved, files, turns, turn_ends, stats, since_text, until_text)
    if not turns and not turn_ends:
        hint = "过滤条件内没有" if (args.since or args.until) else "日志里没有"
        print(f"{hint} realtime_turn / turn_end 样本（读取 {len(files)} 个文件，位置: {resolved}）。"
              f"确认日志级别为 Debug 且有实时语音对话记录。", file=sys.stderr)
        if args.json:
            print(json.dumps(report, ensure_ascii=False, indent=2))
        return 2

    if args.json:
        print(json.dumps(report, ensure_ascii=False, indent=2))
    else:
        print(render_text(report))
    return 0


if __name__ == "__main__":
    sys.exit(main())
