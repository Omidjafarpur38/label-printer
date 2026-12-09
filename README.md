# Flow Print (فلو پرینت) — repository `label-printer`

Flow Print is the open-source (MIT, see `LICENSE`) Windows print agent for the jeans-production-erp label workflow. The repository, executable, data folder and protocol identifiers keep the historical name `LabelPrinter*`; see `docs/flow-print/migration.md`. Real-VM install/update/rollback tests passed; it has not been used with a physical printer.

| Area | State |
|---|---|
| Core: job identity, state machine, durable journal, outbox | implemented; automated tests |
| ERP synchronisation and HTTPS transport | implemented; tested against a mock and, manually, against the real ERP backend on loopback |
| Windows RAW spooler, DPAPI credential store | implemented; tested on a Windows CI runner with a file-backed print queue |
| Control window (local Persian page in an Edge app window), autostart, single instance | implemented; tested on Linux and, for install behaviour, on Windows CI; **not seen on a real desktop** |
| Installer (per-user) | implemented; install/upgrade/uninstall tested on a Windows CI runner |
| Physical printing | **not tested** |
| Signed update notice (own ECDSA key; product/arch/tag/revocation inside the signed manifest) | implemented; tested on loopback with a fake launcher |
| Authenticode signing, Windows Service, automatic post-update health check and rollback, journal compaction | not implemented |

## Build and test

Requires the .NET 10 SDK (see `docs/tooling.md`). One NuGet package is referenced (`BouncyCastle.Cryptography` 2.7.0, exact pin, for update-signature verification; see `THIRD-PARTY-NOTICES.txt`).

```bash
dotnet restore LabelPrinter.slnx --locked-mode
```

```bash
dotnet build LabelPrinter.slnx --no-restore
```

```bash
dotnet run --project tests/LabelPrinter.Agent.Core.Tests --no-build
```

The test program prints one line per test and exits non-zero if any test fails. An optional argument filters
by name, e.g. `-- Journal`.

## Documents

- `docs/setup-guide.md` — install, configure, pair, run, diagnose, remove
- `docs/recovery.md` — quarantine, corrupt or restored journals, unknown jobs
- `docs/integration-testing.md` — what was tested against what, and what was not
- `docs/architecture.md`, `docs/durability.md` — design and its limits
- `docs/a2-mock-integration.md` — synchronisation rules
- `docs/erp-baseline.md` — ERP contract as read from source, and discrepancies
- `docs/tooling.md` — SDK, CI actions, installer tooling
- `docs/flow-print/` — rename/migration table, ERP contract + change requests, ambiguous-outcome procedure, release guide, manual Windows ticket
- `docs/releases/` — release notes

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [@Omidjafarpur38](https://github.com/Omidjafarpur38)
- Approvers: [@Omidjafarpur38](https://github.com/Omidjafarpur38)
- Privacy policy: [docs/privacy.md](docs/privacy.md). The program contacts only the ERP server that issued the pairing code, and only as described there.

## License

MIT, see [LICENSE](LICENSE).
