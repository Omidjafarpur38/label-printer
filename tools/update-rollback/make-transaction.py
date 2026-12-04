#!/usr/bin/env python3
# Test tooling only. Builds what the program's "prepare" step writes before an update: a verified-looking backup of the program folder
# (manifest.json with SHA-256 per file) and a transaction.json in state Staged. Used by scenario.sh to drive the REAL update guard
# against REAL processes on Linux. usage: make-transaction.py <app dir> <data dir> <from version> <to version>
import hashlib, json, os, shutil, sys, uuid, datetime
app, data, frm, to = sys.argv[1:5]
backup = os.path.join(data, 'update', 'backup-' + frm)
files = []
for root, _, names in os.walk(app):
    for n in names:
        rel = os.path.relpath(os.path.join(root, n), app).replace(os.sep, '/')
        if '/' not in rel and n.lower().startswith('unins'): continue
        dest = os.path.join(backup, 'files', rel); os.makedirs(os.path.dirname(dest), exist_ok=True)
        shutil.copy2(os.path.join(root, n), dest)
        b = open(dest, 'rb').read(); files.append({'Path': rel, 'Sha256': hashlib.sha256(b).hexdigest(), 'Size': len(b)})
now = datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')
json.dump({'Schema': 1, 'Version': frm, 'CreatedAt': now, 'Files': sorted(files, key=lambda f: f['Path'])}, open(os.path.join(backup, 'manifest.json'), 'w'))
txn = {'Id': str(uuid.uuid4()), 'FromVersion': frm, 'ToVersion': to, 'InstallerName': 'fake-installer', 'AppDir': app, 'BackupDir': backup,
       'AgentWasRunning': True, 'State': 'Staged', 'StartedAt': now, 'Schema': 1}
json.dump(txn, open(os.path.join(data, 'update', 'transaction.json'), 'w'), indent=1)
