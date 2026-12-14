## Summary

<!-- What does this change do, and why? -->

## Related ADR / Issue

<!-- e.g. ADR-0NN, #123, or "None" -->

## Checklist

- [ ] `dotnet build Examen.slnx --no-incremental` passes with **0 warnings, 0 errors**
- [ ] `dotnet test Examen.slnx --no-build` is **100% green** (tests are deterministic and offline)
- [ ] `ArchitectureBoundaryTests` pass; no new `#pragma warning disable` or `.editorconfig` suppressions (only `OPENAI001` in `Examen.Agents/Providers` is allowed)
- [ ] Bug fixes include a regression test
- [ ] New or changed decisions follow `docs/adr/TEMPLATE.md` and `docs/CODING-STANDARDS.md` section 6
- [ ] Commits follow Conventional Commits, with no AI attribution trailers
- [ ] Clean-room: no code, prompts, rules or names reused from external commercial projects
