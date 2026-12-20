# MW-GC.EventManager

EventManager helps organize gaming events: maintain games, activities, themes and
holidays, generate filtered activity selections, reroll slots, save events and
select winners.

## Architecture

- **Web** — .NET 10 Blazor WebAssembly UI with Fluent UI; calls `/api/*`.
- **API** — .NET 10 Azure Functions v4 isolated worker; handles CRUD for the
  library and Events, backed by Azure Table Storage. The Web builds each
  Event's selections itself and saves them through the API.
- **Shared** — models and storage entities used by both.
- **Tests** — three MSTest projects: `MW-GC.EventManager.Api.Tests` for the API
  logic, `MW-GC.EventManager.Web.Tests` for the Web UI, which renders pages
  with bUnit, and `MW-GC.EventManager.E2ETests`, browser tests that drive the
  running app with Playwright (see "Browser tests" below).

Production deployment uses Azure Static Web Apps and Azure Functions. The
[Web routing configuration](MW-GC.EventManager.Web/staticwebapp.config.json)
restricts application and API access to the `admin` role.

The Function App is a bring-your-own backend linked to the Static Web App. The
`admin` role is enforced by the Static Web App route table, and the linked
backend accepts traffic only through the Static Web App.

## Deployment

A push to `main` deploys. The Function App workflow
(`.github/workflows/func-deploy-prod.yml`) runs when the push changes
`MW-GC.EventManager.API` or `MW-GC.EventManager.Shared`, and can also be started
by hand; the Static Web App workflow (`swa-deploy-prod.yml`) runs when it changes
`MW-GC.EventManager.Web` or `MW-GC.EventManager.Shared`. Deploy the API before
the Web. A push that changes Shared starts both workflows at once with no order
between them, so until the Function App deploy finishes a new Web can reach the
old API, which lacks a new route such as `/api/series`, and those calls fail.
Check that the API deploy has finished before relying on the new Web.

The API also runs `ExtendSeries`, a timer function that extends every Series'
Occurrences once a day at 04:00 UTC (`0 0 4 * * *`). The schedule is read in
UTC only while the Function App has no `WEBSITE_TIME_ZONE` app setting; leave
it unset. A timer needs Blob storage as well as Table storage: the Functions
host keeps the timer's schedule monitor and singleton lock in the
`AzureWebJobsStorage` account's Blob service. With identity-based storage
(`AzureWebJobsStorage__accountName`, which the API also reads for its Table
client), give the Function App's identity Blob data rights on that account
besides its Table data rights.

The run reports Succeeded even when some Series failed. Each failed Series logs
an Error, `Extending Series {SeriesId} failed; the next daily run tries it
again.`, and the run then ends with one Error line instead of its usual summary:
`Series extension: {Seen} Series seen, {Created} Occurrences created, {Failed}
Series failed: {FailedIds}.` Set an alert on that line where the Function App's
logs go (Application Insights, when configured).

Two more timers, `PostDueEventsToDiscord` and `CloseDueDiscordVotes`, run every
15 minutes in UTC (`0 */15 * * * *`) and do nothing until their switch
(**Automation**, **Close votes automatically**) is turned on on the Settings page.
The Discord bot token is kept in Key Vault: set the `EM_KEYVAULT_URI` app setting
to the vault's address, and give the Function App's managed identity the **Key
Vault Secrets Officer** role on that vault. The steps are in
[Discord setup](docs/discord-setup.md).

## Prerequisites and setup

Install the .NET 10 SDK. For the full local app, also install Azure Functions
Core Tools v4, Azurite with Table and Blob support (the daily timer needs Blob;
the plain `azurite` command below serves both), and the Azure Static Web Apps
CLI (`swa`). The npm-based tools require Node.js and npm.

From the repository root:

```sh
dotnet restore MW-GC.EventManager.slnx
```

Create `MW-GC.EventManager.API/local.settings.json` (already git-ignored):

```json
{
  "IsEncrypted": false,
  "Values": {
    "AzureWebJobsStorage": "UseDevelopmentStorage=true",
    "FUNCTIONS_WORKER_RUNTIME": "dotnet-isolated"
  }
}
```

Keep credentials and local settings out of commits. Leave
`AzureWebJobsStorage__accountName` unset locally: the API prefers that
identity-based Azure configuration over the connection string when present.

## Run locally

Run each block in a separate terminal, starting from the repository root:

```sh
# 1. Storage emulator; keep its data outside the repository
azurite --location ../eventmanager-azurite
```

```sh
# 2. API (default port 7071)
cd MW-GC.EventManager.API
func start
```

```sh
# 3. Web development server (port 5221)
dotnet run --project MW-GC.EventManager.Web/MW-GC.EventManager.Web.csproj --launch-profile http
```

```sh
# 4. Same-origin Web/API proxy (port 4280)
swa start http://localhost:5221 --api-devserver-url http://localhost:7071 --swa-config-location MW-GC.EventManager.Web
```

Open `http://localhost:4280` after the services are ready. In the local SWA mock
sign-in screen, include the `admin` role; this is emulated authentication, not a
production login. Add games and activities before generating an event.

The Web client defaults to its own origin for API calls, so use the proxy rather
than opening port 5221 directly. To override the backend, create Web
`wwwroot/appsettings.json` with `ApiBaseUrl`; cross-origin use also requires API
CORS configuration. Never put secrets in browser configuration.

## Build and test

Run from the repository root:

```sh
dotnet build MW-GC.EventManager.slnx
dotnet test MW-GC.EventManager.slnx
```

The solution-wide commands are the entry point. To run one test project:

```sh
# API logic tests (MSTest)
dotnet test MW-GC.EventManager.Api.Tests/MW-GC.EventManager.Api.Tests.csproj

# Web UI tests (MSTest + bUnit)
dotnet test MW-GC.EventManager.Web.Tests/MW-GC.EventManager.Web.Tests.csproj
```

Package restore requires access to NuGet or a populated local package cache.

### Storage tests (Azurite)

Four API tests (two in `StorageQueryAzuriteTests`, two in
`DiscordStoreAzuriteTests`) run against real Table Storage instead of the
in-memory tables. They are reported as skipped (inconclusive)
unless `EM_AZURITE_CONNECTION` is set to an Azurite connection string, so the
solution-wide `dotnet test` needs no emulator. A blank value counts as unset.
Each test deletes the rows it seeded.

Point `EM_AZURITE_CONNECTION` only at a throwaway local Azurite, never at shared
or production storage. The tests also skip when the connection string would
reach a host that is not a loopback address (`localhost`, `127.0.0.1`, `::1`).

```sh
# Azurite running with its default ports
EM_AZURITE_CONNECTION=UseDevelopmentStorage=true \
  dotnet test MW-GC.EventManager.Api.Tests/MW-GC.EventManager.Api.Tests.csproj
```

### Browser tests (E2E)

`MW-GC.EventManager.E2ETests` drives the running app in headless Chromium with
Playwright for .NET. Its tests are reported as skipped (inconclusive) unless
`EM_E2E_URL` names the app, so the solution-wide `dotnet test` needs no browsers
and no stack. The `E2E - Browser tests` workflow runs them on pushes and pull
requests; it is separate from the main CI and not a required check. It also sets
`EM_E2E_REQUIRED=1`, which makes a test fail instead of skip when `EM_E2E_URL`
is missing, so the check cannot pass without running a flow.

To run them locally:

```sh
# 1. Build, then install Chromium for Playwright (once; needs PowerShell, `pwsh`)
dotnet build MW-GC.EventManager.slnx
pwsh MW-GC.EventManager.E2ETests/bin/Debug/net10.0/playwright.ps1 install chromium

# 2. Start the stack as in "Run locally" above (Azurite, API, Web, SWA proxy)

# 3. Point the tests at the SWA proxy and run them
EM_E2E_URL=http://localhost:4280 dotnet test MW-GC.EventManager.E2ETests/MW-GC.EventManager.E2ETests.csproj
```

The tests sign in by setting the SWA emulator's `StaticWebAppsAuthCookie`
cookie with the `admin` role, so no mock login form is involved. This works only
against the local emulator, never against a deployed Static Web App.

## Contributing

- Branch from `dev` when it exists; otherwise use the default branch. Use a
  focused branch such as `feat/short-description` or `docs/short-description`.
- **Target pull requests at `dev` when it exists**, not `main`; otherwise target
  the repository's default branch.
- Keep changes scoped, add regression tests for behavior changes, and run the
  build and relevant tests above before requesting review.
- Use conventional commits, for example `docs(readme): clarify local setup`.
  Include the purpose, related issue, checks/results and limitations in the PR.
- Do not commit secrets, generated build output or local emulator data.

## Further documentation

- [Idempotent customized event creates](docs/idempotent-event-creates.md) — how
  `POST /api/events` uses the `Idempotency-Key` header so retries do not
  create duplicate events.
- [Customized event create retries](docs/event-create-retries.md) — moved;
  points to the idempotent creates guide.
- [Discord setup](docs/discord-setup.md) — create the bot, invite it, and
  connect it on the Settings page (token, ids, connection check), and how
  Events are posted and their votes closed, by hand or automatically.
- Agent guides: [issue tracker](docs/agents/issue-tracker.md),
  [triage labels](docs/agents/triage-labels.md) and
  [domain docs](docs/agents/domain.md).
- [Solution/project layout](MW-GC.EventManager.slnx).
- [API startup and storage configuration](MW-GC.EventManager.API/Program.cs).
- [Web startup and API configuration](MW-GC.EventManager.Web/Program.cs).
- [Web launch profile](MW-GC.EventManager.Web/Properties/launchSettings.json).
- [License](LICENSE.txt).
