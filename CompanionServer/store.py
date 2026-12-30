"""本地对话存储：SQLite 单文件，全部留在本机，不上传。

表:
  sessions   会话
  messages   消息（source 区分 user/reply/proactive/event）
  memories   人设长期记忆摘要
  triggers   触发审计与冷却去重
"""
from __future__ import annotations

import json
import sqlite3
import threading
from contextlib import contextmanager
from datetime import datetime, timedelta
from typing import Any, Iterator

import config

_LOCK = threading.RLock()


def now_iso() -> str:
    return datetime.now().isoformat(timespec="seconds")


@contextmanager
def _conn() -> Iterator[sqlite3.Connection]:
    config.DB_PATH.parent.mkdir(parents=True, exist_ok=True)
    c = sqlite3.connect(str(config.DB_PATH), timeout=10, check_same_thread=False)
    c.row_factory = sqlite3.Row
    c.execute("PRAGMA journal_mode=WAL")
    try:
        yield c
        c.commit()
    finally:
        c.close()


def init_db() -> None:
    with _LOCK, _conn() as c:
        c.executescript(
            """
            CREATE TABLE IF NOT EXISTS sessions (
                id          TEXT PRIMARY KEY,
                persona_id  TEXT NOT NULL,
                title       TEXT NOT NULL DEFAULT '',
                started_at  TEXT NOT NULL,
                updated_at  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS messages (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id  TEXT NOT NULL,
                role        TEXT NOT NULL,
                content     TEXT NOT NULL,
                source      TEXT NOT NULL DEFAULT 'user',
                app_ctx     TEXT NOT NULL DEFAULT '',
                created_at  TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_msg_session ON messages(session_id, id);
            CREATE TABLE IF NOT EXISTS memories (
                persona_id  TEXT PRIMARY KEY,
                summary     TEXT NOT NULL DEFAULT '',
                updated_at  TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS triggers (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                kind        TEXT NOT NULL,
                app_id      TEXT NOT NULL DEFAULT '',
                fired_at    TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_trg_kind ON triggers(kind, app_id, fired_at);
            """
        )


def create_session(session_id: str, persona_id: str, title: str = "") -> None:
    with _LOCK, _conn() as c:
        c.execute(
            "INSERT OR IGNORE INTO sessions(id, persona_id, title, started_at, updated_at) VALUES(?,?,?,?,?)",
            (session_id, persona_id, title, now_iso(), now_iso()),
        )


def touch_session(session_id: str) -> None:
    with _LOCK, _conn() as c:
        c.execute("UPDATE sessions SET updated_at=? WHERE id=?", (now_iso(), session_id))


def session_exists(session_id: str) -> bool:
    with _LOCK, _conn() as c:
        return c.execute("SELECT 1 FROM sessions WHERE id=?", (session_id,)).fetchone() is not None


def append_message(
    session_id: str,
    role: str,
    content: str,
    source: str = "user",
    app_ctx: dict[str, Any] | None = None,
) -> int:
    with _LOCK, _conn() as c:
        cur = c.execute(
            "INSERT INTO messages(session_id, role, content, source, app_ctx, created_at) VALUES(?,?,?,?,?,?)",
            (
                session_id,
                role,
                content,
                source,
                json.dumps(app_ctx or {}, ensure_ascii=False),
                now_iso(),
            ),
        )
        c.execute("UPDATE sessions SET updated_at=? WHERE id=?", (now_iso(), session_id))
        return int(cur.lastrowid)


def recent_messages(session_id: str, limit: int) -> list[dict[str, str]]:
    with _LOCK, _conn() as c:
        rows = c.execute(
            "SELECT role, content FROM messages WHERE session_id=? ORDER BY id DESC LIMIT ?",
            (session_id, limit),
        ).fetchall()
    return [{"role": r["role"], "content": r["content"]} for r in reversed(rows)]


def history(session_id: str, limit: int = 100) -> list[dict[str, Any]]:
    with _LOCK, _conn() as c:
        rows = c.execute(
            "SELECT id, role, content, source, app_ctx, created_at "
            "FROM messages WHERE session_id=? ORDER BY id DESC LIMIT ?",
            (session_id, limit),
        ).fetchall()
    out = []
    for r in reversed(rows):
        d = dict(r)
        d["app_ctx"] = json.loads(d["app_ctx"] or "{}")
        out.append(d)
    return out


def get_memory(persona_id: str) -> str:
    with _LOCK, _conn() as c:
        row = c.execute("SELECT summary FROM memories WHERE persona_id=?", (persona_id,)).fetchone()
    return row["summary"] if row else ""


def set_memory(persona_id: str, summary: str) -> None:
    with _LOCK, _conn() as c:
        c.execute(
            "INSERT INTO memories(persona_id, summary, updated_at) VALUES(?,?,?) "
            "ON CONFLICT(persona_id) DO UPDATE SET summary=excluded.summary, updated_at=excluded.updated_at",
            (persona_id, summary, now_iso()),
        )


def record_trigger(kind: str, app_id: str = "") -> None:
    with _LOCK, _conn() as c:
        c.execute(
            "INSERT INTO triggers(kind, app_id, fired_at) VALUES(?,?,?)",
            (kind, app_id, now_iso()),
        )


def last_trigger_at(kind: str, app_id: str) -> datetime | None:
    with _LOCK, _conn() as c:
        row = c.execute(
            "SELECT fired_at FROM triggers WHERE kind=? AND app_id=? ORDER BY id DESC LIMIT 1",
            (kind, app_id),
        ).fetchone()
    if not row:
        return None
    try:
        return datetime.fromisoformat(row["fired_at"])
    except ValueError:
        return None


def proactive_count_today() -> int:
    today = datetime.now().date().isoformat()
    with _LOCK, _conn() as c:
        row = c.execute(
            "SELECT COUNT(*) AS n FROM triggers WHERE kind='idle' AND substr(fired_at,1,10)=?",
            (today,),
        ).fetchone()
    return int(row["n"]) if row else 0


def message_count(session_id: str) -> int:
    with _LOCK, _conn() as c:
        row = c.execute("SELECT COUNT(*) AS n FROM messages WHERE session_id=?", (session_id,)).fetchone()
    return int(row["n"]) if row else 0


def trim_messages(session_id: str, keep_recent: int) -> int:
    """只保留最近 keep_recent 条消息，返回删除条数。压缩摘要另存 memories 表。"""
    with _LOCK, _conn() as c:
        rows = c.execute(
            "SELECT id FROM messages WHERE session_id=? ORDER BY id DESC LIMIT ?",
            (session_id, keep_recent),
        ).fetchall()
        if not rows:
            return 0
        min_id = min(r["id"] for r in rows)
        cur = c.execute("DELETE FROM messages WHERE session_id=? AND id<?", (session_id, min_id))
        return cur.rowcount


def commit_compaction(session_id: str, persona_id: str, previous: str,
                      summary: str, ids: list[int]) -> int:
    """只删除本次确实提交给模型的消息，摘要和删除在同一个事务内完成。"""
    if not ids or not summary.strip():
        return 0
    with _LOCK, _conn() as c:
        c.execute("BEGIN IMMEDIATE")
        row = c.execute("SELECT summary FROM memories WHERE persona_id=?", (persona_id,)).fetchone()
        if (row["summary"] if row else "") != previous:
            return 0
        rows = c.execute(
            "SELECT id FROM messages WHERE session_id=? AND id<=? ORDER BY id",
            (session_id, ids[-1]),
        ).fetchall()
        if [r["id"] for r in rows] != ids:
            return 0
        c.execute(
            "INSERT INTO memories(persona_id,summary,updated_at) VALUES(?,?,?) "
            "ON CONFLICT(persona_id) DO UPDATE SET summary=excluded.summary,updated_at=excluded.updated_at",
            (persona_id, summary, now_iso()),
        )
        return c.execute("DELETE FROM messages WHERE session_id=? AND id<=?",
                         (session_id, ids[-1])).rowcount


def clear_messages(session_id: str) -> int:
    with _LOCK, _conn() as c:
        cur = c.execute("DELETE FROM messages WHERE session_id=?", (session_id,))
        return cur.rowcount


def list_sessions(limit: int = 50) -> list[dict[str, Any]]:
    with _LOCK, _conn() as c:
        rows = c.execute(
            "SELECT id, persona_id, title, started_at, updated_at FROM sessions "
            "ORDER BY updated_at DESC LIMIT ?",
            (limit,),
        ).fetchall()
    return [dict(r) for r in rows]


def last_interaction_at(session_id: str) -> datetime | None:
    with _LOCK, _conn() as c:
        row = c.execute(
            "SELECT created_at FROM messages WHERE session_id=? AND source IN ('user','reply') "
            "ORDER BY id DESC LIMIT 1",
            (session_id,),
        ).fetchone()
    if not row:
        return None
    try:
        return datetime.fromisoformat(row["created_at"])
    except ValueError:
        return None


def is_stale(ts: datetime | None, minutes: float) -> bool:
    if ts is None:
        return False
    return datetime.now() - ts >= timedelta(minutes=minutes)
