# Tests

All tests live in `FuseraftCli.Tests` and target `net10.0`. The suite uses **xUnit** with **Moq** for mocking and **coverlet** for coverage collection.

## Running

```bash
dotnet test tests/FuseraftCli.Tests
```

## End to end

`tests/e2e/factory.sh` runs a software factory with the real binary and a scripted, OpenAI-compatible model
(`tests/e2e/fake_model.py`): two work items go through a builder's parallel lanes, are committed on their branches,
and are reviewed and marked done. It needs git and python3, runs in a temporary `FUSERAFT_HOME`, and CI runs it on
every pull request.

```bash
./build.sh && tests/e2e/factory.sh
```

## Test files

| File | What it covers |
|------|----------------|
| `TeamCompilerTests.cs` | Team files load strictly (case-insensitive keys, no duplicates) and compile to the state machine, gates and prompts |
| `BuiltinTemplatesTests.cs` | Every built-in template and `config/examples` file compiles, passes the template check and names only real routes |
| `TemplateRendererTests.cs` | `{{variable}}` rendering: dropped lines, `\{{` escapes, unknown names |
| `TemplateLoaderTests.cs` | Template folders, manifests and lone team files load strictly |
| `TemplateCatalogTests.cs` | Project, user and built-in templates resolve by precedence; retired names |
| `TemplateScaffolderTests.cs` | Variable values resolve, and a template renders and compiles before anything is written |
| `TeamLintTests.cs` | Instructions that name a route the agent doesn't have |
| `HandoffRouteFunctionTests.cs` | The `handoff` tool's `route_keyword` is an enum of the step's routes |
| `HandoffPluginTests.cs` | Handoff tool calls drive state-machine routing |
| `StateMachineSelectionStrategyTests.cs` | Gate failures, approvals, parallel gates, and corrections that reach handoff agents |
| `OrchestratorConfigLoaderTests.cs` | Global provider defaults only fill models on the same provider |
| `ApiKeyValidatorTests.cs` | Startup key probes use the inferred endpoint and Anthropic's headers |
| `AgentFactoryTests.cs` | `AgentFactory` rejects invalid configs before any network call |
| `ChangeTrackerTests.cs` | `ChangeTracker` records and serialises file-write events |
| `ContextWindowFilterTests.cs` | Context window filtering trims messages to stay within token limits |
| `FileSystemPluginTests.cs` | `FileSystemPlugin` read/write/list tool behaviour |
| `AnyFileWrittenValidatorTests.cs` | The `anyFileWritten` gate: a file written this turn, or a matching shell command |
| `HttpPluginTests.cs` | `HttpPlugin` GET/POST tools, error handling, and response mapping |
| `JsonSessionStoreTests.cs` | `JsonSessionStore` persists and restores session state |
| `MemoryExtractorTests.cs` | Memory extractor parses facts from model responses |
| `MemoryStoreTests.cs` | `MemoryStore` CRUD and scoped recall |
| `ProcessHelperTests.cs` | `ProcessHelper` captures stdout/stderr and exit codes |
| `RequireReviewJudgementValidatorTests.cs` | Validator requires an explicit review judgement |
| `ShellPluginTests.cs` | `ShellPlugin` executes commands and surfaces results |
| `StrategyFactoryTests.cs` | `StrategyFactory` resolves the right selection strategy per config |
| `ValidateConfigCommandTests.cs` | `validate-config` CLI command catches malformed configs |
