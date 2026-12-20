#Requires -Version 5.1
<#
Minimal SQLite access for UI harnesses through winsqlite3.dll, which ships with Windows 10 and later.
It seeds and inspects sandbox databases only: every call refuses a path outside this user's Temp folder.
Dot-source it, then call Invoke-SqliteFixture (statements, no rows) or Read-SqliteFixture (one column).
#>
if (-not ('ScFixture.Sqlite' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace ScFixture
{
    public static class Sqlite
    {
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_finalize(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern IntPtr sqlite3_errmsg(IntPtr db);

        private static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }

        private static string Text(IntPtr pointer, int bytes)
        {
            if (pointer == IntPtr.Zero) return null;
            var buffer = new byte[bytes];
            Marshal.Copy(pointer, buffer, 0, bytes);
            return Encoding.UTF8.GetString(buffer);
        }

        // Runs one statement and returns the first column of every row (null for SQL NULL).
        public static List<string> Query(string path, string sql, bool write)
        {
            IntPtr db;
            int opened = sqlite3_open_v2(Utf8(path), out db, write ? 2 : 1, IntPtr.Zero); // READWRITE or READONLY; never CREATE
            try
            {
                if (opened != 0) throw new InvalidOperationException("Could not open the sandbox database (" + opened + ").");
                sqlite3_busy_timeout(db, 10000);
                IntPtr statement;
                if (sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero) != 0)
                    throw new InvalidOperationException("SQL error: " + Marshal.PtrToStringAnsi(sqlite3_errmsg(db)));
                var rows = new List<string>();
                try
                {
                    int step;
                    while ((step = sqlite3_step(statement)) == 100)
                        rows.Add(Text(sqlite3_column_text(statement, 0), sqlite3_column_bytes(statement, 0)));
                    if (step != 101) throw new InvalidOperationException("SQL error: " + Marshal.PtrToStringAnsi(sqlite3_errmsg(db)));
                }
                finally { sqlite3_finalize(statement); }
                return rows;
            }
            finally { if (db != IntPtr.Zero) sqlite3_close(db); }
        }
    }
}
'@
}

function Assert-SqliteFixturePath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (-not $full.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'SqliteFixture only opens sandbox databases under this user''s Temp folder.'
    }
    return $full
}

function Invoke-SqliteFixture([string]$Path, [string[]]$Sql) {
    $full = Assert-SqliteFixturePath $Path
    foreach ($statement in $Sql) { $null = [ScFixture.Sqlite]::Query($full, $statement, $true) }
}

function Read-SqliteFixture([string]$Path, [string]$Sql) {
    $full = Assert-SqliteFixturePath $Path
    return ,@([ScFixture.Sqlite]::Query($full, $Sql, $false))
}
