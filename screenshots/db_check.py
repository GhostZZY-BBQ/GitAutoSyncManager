import sqlite3

c = sqlite3.connect(r'F:\GitAutoSyncManager\screenshots\gasM-snapshot.db')
print('history count =', c.execute('SELECT COUNT(*) FROM history').fetchone()[0])
print("ManualUpload count =", c.execute("SELECT COUNT(*) FROM history WHERE kind='ManualUpload'").fetchone()[0])
print("ScheduledUpload count =", c.execute("SELECT COUNT(*) FROM history WHERE kind='ScheduledUpload'").fetchone()[0])
for k in ('upload.last.at', 'upload.last.trigger', 'upload.last.result', 'upload.last.summary'):
    row = c.execute('SELECT value FROM settings WHERE key=?', (k,)).fetchone()
    print(k, '=', row[0] if row else None)
row = c.execute('SELECT last_sync_at, state FROM repositories WHERE id=1').fetchone()
print('repo last_sync_at =', row[0], '| state =', row[1])
c.close()