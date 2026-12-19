import sqlite3
con = sqlite3.connect(r'C:\Users\Administrator\AppData\Local\GasM\gasM.db')
print("last 5 history rows:")
for r in con.execute("SELECT id, repo_id, kind, substr(message,1,60), created_at FROM history ORDER BY id DESC LIMIT 5"):
    print("  ", r)