import sqlite3, subprocess
con = sqlite3.connect(r'C:\Users\Administrator\AppData\Local\GasM\gasM.db')
print("history total:", con.execute("SELECT COUNT(*) FROM history").fetchone()[0])
for kind in ('ManualUpload', 'ScheduledUpload', 'Conflict'):
    print(f"  {kind}:", con.execute("SELECT COUNT(*) FROM history WHERE kind=?", (kind,)).fetchone()[0])
print("settings upload keys:")
for r in con.execute("SELECT key, value FROM settings WHERE key LIKE 'upload.%'"):
    print("  ", r[0], "=", r[1])
repo = r'E:\DSH日常工作区\GasMVerify\work'
def git(*args):
    p = subprocess.run(['git', '-C', repo] + list(args), capture_output=True, text=True, encoding='utf-8', errors='replace')
    return (p.stdout.strip() + p.stderr.strip()).strip()
print("\n== fixture work repo ==")
print("HEAD:", git('log', '--oneline', '-1'))
print("status:", git('status', '--short') or '(clean)')
print("remotes:", git('remote', '-v'))
print("ahead/behind vs origin/main:", git('rev-list', '--left-right', '--count', 'origin/main...HEAD'))