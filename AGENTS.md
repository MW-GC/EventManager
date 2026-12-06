# EventManager

.NET 10 solution: Blazor WebAssembly UI, Azure Functions API, shared entities, and MSTest test projects (API tests, and Web tests that render pages with bUnit).
Run `dotnet test MW-GC.EventManager.slnx` and `dotnet build MW-GC.EventManager.slnx` before submitting changes. Use conventional commits and target pull requests at `dev`; do not merge or deploy without authorization.
Keep a source file under about 400 lines; split it into components or classes before it grows past that.
Name new test methods in PascalCase with an underscore between the parts, such as `AnUpdateThatOmitsThem_UnsetsThem` (the majority style across the three test projects). Existing names, including the snake_case sentences in some API test classes, are not renamed.

## Agent skills

### Issue tracker

GitHub Issues in MW-GC/EventManager. See `docs/agents/issue-tracker.md`.

### Triage labels

Use the default five triage roles. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context layout. See `docs/agents/domain.md`.
