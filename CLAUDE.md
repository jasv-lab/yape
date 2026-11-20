# yape — notes for Claude

- **Personal pet project, public repo.** No employer names, work hosts, registries, emails or branding anywhere
  (code, docs, commits, examples). Git identity is set repo-locally to the personal address; don't change it.
- Stack and conventions mirror `../yadbc` (sibling repo) — when in doubt about hosting, packaging, MCP wiring,
  localhost hardening or UI patterns, look at how yadbc does it and reuse.
- Design lives in `docs/design.md`; update it when a decision changes.
- TS: no semicolons. Angular zoneless, CDK + Tailwind, RxJS for async, signals only at the template boundary.
- Originals are never written by the app. Edits are recipes; pixels exist only on export.
