import sqlite3, sys

path = sys.argv[1] if len(sys.argv) > 1 else r'F:\GitAutoSyncManager\screenshots\gasM-snapshot.db'
c = sqlite3.connect(path)
print('user_version =', c.execute('PRAGMA user_version').fetchone()[0])
print('repositories:')
for r in c.execute('SELECT id, name, path, auto_commit, auto_push, enabled, state FROM repositories'):
    print('  ', r)
print('settings (upload.* / migrated*):')
for r in c.execute("SELECT key, value FROM settings WHERE key LIKE 'upload.%' OR key LIKE '%migrated%' ORDER BY key"):
    print('  ', r)
print('history count =', c.execute('SELECT COUNT(*) FROM history').fetchone()[0])
print('history kinds:')
for r in c.execute('SELECT kind, COUNT(*) FROM history GROUP BY kind'):
    print('  ', r)
c.close()