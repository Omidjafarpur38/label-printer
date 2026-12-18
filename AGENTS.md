# Agent Guide — label-printer

Read `CLAUDE.md` for project rules before editing. If a matching project skill applies, load it first. Preserve existing user changes. No writes on `main`/`master`, commits, pushes, PRs, merges, deploys or destructive git commands without explicit approval. Never put secrets in code, logs, outputs or commits. Minimal patches only; no unrelated rewrites/formatting/dependencies. Run risk-appropriate checks and report actual results.

## Graphify / token routing
`graphify-out/graph.json` exists. For codebase questions run `graphify query "<question>" --budget 1200` first (then at most one focused `query --budget 600`, `path` or `explain` if needed). Never read `graph.json`, `GRAPH_REPORT.md` or `SKILL.md` directly just to answer, and do not rebuild/update the graph unless needed (dirty graph files are normal). Verify findings in the targeted source and stop once the flow is verified.
For plain text use `rg` (not raw grep); for structural code search use `ast-grep`/`sg -p` (e.g. `sg -p 'function $F($$$) { $$$ }' <path>`); cap grep≤2 and glob≤1 when the graph exists. For a whole subsystem use `repomix <path>`, read only `repomix-output.xml`, then delete it. After code edits run `graphify update .`. Hooks/workflow keep the graph in sync; never commit `repomix-output.xml`.
