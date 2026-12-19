import sqlite3

c = sqlite3.connect(r'F:\GitAutoSyncManager\screenshots\gasM-snapshot.db')
print('user_version =', c.execute('PRAGMA user_version').fetchone()[0])
print('tables:')
for r in c.execute("SELECT name FROM sqlite_master WHERE type='table' ORDER BY name"):
    print('  ', r[0])
print('schemas:')
for r in c.execute("SELECT sql FROM sqlite_master WHERE type='table' AND sql NOT NULL"):
    print(r[0])
    print('---')
c.close()