import sqlite3, sys
con = sqlite3.connect(r'C:\Users\Administrator\AppData\Local\GasM\gasM.db')
tables = [r[0] for r in con.execute("SELECT name FROM sqlite_master WHERE type='table'")]
print("tables:", tables)
for t in tables:
    cols = [c[1] for c in con.execute(f"PRAGMA table_info({t})")]
    print(f"\n== {t} == cols: {cols}")
    if 'path' in cols or 'Path' in cols:
        pathcol = 'path' if 'path' in cols else 'Path'
        for r in con.execute(f"SELECT * FROM {t} LIMIT 10"):
            print("  ", r)