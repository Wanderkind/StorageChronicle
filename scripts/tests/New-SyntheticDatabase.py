"""Creates an invented snapshot database for performance tests. Paths and sizes are synthetic.

Usage: python -I New-SyntheticDatabase.py <output.db> <snapshots> <files-per-snapshot>
"""
import random
import sqlite3
import sys
from datetime import datetime, timedelta, timezone

path, snapshots, files = sys.argv[1], int(sys.argv[2]), int(sys.argv[3])
random.seed(7)
db = sqlite3.connect(path)
db.executescript("""
CREATE TABLE snapshots (id INTEGER PRIMARY KEY AUTOINCREMENT, root_path TEXT NOT NULL, volume_root TEXT NOT NULL,
    started_utc TEXT NOT NULL, finished_utc TEXT NOT NULL, volume_capacity_bytes INTEGER NULL,
    free_bytes_before INTEGER NULL, free_bytes_after INTEGER NULL);
CREATE TABLE snapshot_files (snapshot_id INTEGER NOT NULL REFERENCES snapshots(id) ON DELETE CASCADE, path TEXT NOT NULL,
    logical_bytes INTEGER NOT NULL, allocated_bytes INTEGER NULL, file_identity TEXT NULL, hardlink_count INTEGER NULL,
    last_write_utc TEXT NOT NULL, PRIMARY KEY (snapshot_id, path));
CREATE INDEX ix_files_identity ON snapshot_files(snapshot_id, file_identity);
CREATE TABLE snapshot_issues (issue_id INTEGER PRIMARY KEY AUTOINCREMENT, snapshot_id INTEGER NOT NULL REFERENCES snapshots(id) ON DELETE CASCADE,
    path TEXT NOT NULL, code TEXT NOT NULL, detail TEXT NOT NULL, severity INTEGER NOT NULL);
CREATE INDEX ix_issues_snapshot ON snapshot_issues(snapshot_id);
""")
base = datetime(2026, 1, 1, tzinfo=timezone.utc)
free = 200 * 1024 ** 3
for s in range(1, snapshots + 1):
    start = base + timedelta(days=s * 3, hours=random.randint(0, 20))
    free -= random.randint(0, 3 * 1024 ** 3)
    db.execute("INSERT INTO snapshots VALUES (?,?,?,?,?,?,?,?)", (s, "C:\\Fixture", "C:\\", start.isoformat(),
               (start + timedelta(minutes=12)).isoformat(), 500 * 1024 ** 3, free, free - 1024 ** 2))
    stamp = start.isoformat()
    rows = ((s, f"C:\\Fixture\\folder{i % 997:03d}\\sub{i % 31:02d}\\file{i:07d}.bin", 1000 + (i * s) % 50000,
             4096 * (1 + (i * s) % 12), f"{i:016x}", 1, stamp) for i in range(files))
    db.executemany("INSERT INTO snapshot_files VALUES (?,?,?,?,?,?,?)", rows)
    db.executemany("INSERT INTO snapshot_issues (snapshot_id, path, code, detail, severity) VALUES (?,?,?,?,?)",
                   [(s, f"C:\\Fixture\\locked{k}", "ACCESS_DENIED", "synthetic", 2) for k in range(s % 3)])
    db.commit()
db.close()
