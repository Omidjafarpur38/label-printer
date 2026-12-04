# Update rollback rehearsal (Linux, real processes, synthetic builds)

`scenario.sh` drives the real `update-guard` command and the real agent processes through a successful update and two failing ones.
It proves the guard, the health reporter, the backup/restore and the process control logic on real processes and real files.
It does **not** prove anything about Windows (installer, named stop event, file locks, DPAPI, autostart); see
`docs/flow-print/update-rollback.md`, "Needs a real Windows device". Nothing here contacts an ERP or a printer.
