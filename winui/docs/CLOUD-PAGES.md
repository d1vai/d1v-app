# Cloud pages

The native pages for the d1v.ai account (Projects now; Chat, Terminal, Community and account
pages later). The Mac app in `apple/D1V/Features` is the reference for behavior and endpoints.

## Pieces

| Where | What |
| --- | --- |
| `src/D1V.Core/Cloud` | API models and clients over `AccountApiClient` (`ProjectsApi`, `CloudProject`, `CloudDeployment`, `CloudLinks`, `CloudDates`) |
| `src/D1V.Workbench/Cloud/Model` | View models and rules, no WinUI types (compiled into `D1V.Workbench.Tests`): routes, back stack, gating, `ProjectsModel`, `ProjectDetailModel`, `CloudStrings` |
| `src/D1V.Workbench/Cloud/*.cs` | The frame: `CloudHostView` (back, signed-out and offline states), `ProjectDetailView` (header and tabs), `CloudContext.cs` (the contract), `CloudAreas` (registry) |
| `src/D1V.Workbench/Cloud/Areas/<Area>` | One folder per area |

The shell shows a sidebar page natively when `CloudAreas.NativeRoute(page)` finds an area for it,
and otherwise opens d1v.ai as before.

## Contract

```csharp
public interface ICloudArea
{
    bool Handles(CloudRoute route);                      // false: the frame offers route.WebUrl
    UIElement Create(CloudRoute route, CloudContext context);
}
public interface ICloudPage { void Refresh(); }          // optional: called when back online
```

`CloudContext`: `Api` (the signed-in `AccountApiClient`), `Account` (user, plan), `Navigator`
(`Push`, `Back`, `Replace`), `Project` (on a project tab: the shared `ProjectDetailModel`),
`Cloud.Projects`, `Services` (`Online`, `Settings`, `Store`), `Shell` (`OpenWeb`, `ShowSignIn`,
`ShowSettings`).

Rules:

- `Create` is only called while signed in. The frame draws the back button, the signed-out state
  and, offline, the "may be out of date" bar; an area handles its own request errors and empty states.
- A view is kept while its page is on the back stack and may be unloaded and loaded again:
  subscribe and connect on `Loaded`, unsubscribe and close sockets on `Unloaded`. Everything is
  dropped on sign-out; app-wide caches must also reset on `AccountStore.SessionEnded`.
- Open only `http`/`https` addresses from the server (`CloudLinks.Web`). Never log tokens or
  `.env` content.
- Tests use a fake `IAccountHttp`, never the backend.

## Where each area plugs in

| Area | Routes | Mac reference |
| --- | --- | --- |
| Chat | `ProjectRoute(id, ProjectTab.Chat)` (the Overview's Open Chat goes there) | `Features/Chat`, `Core/Chat`, `Core/Services/ChatService.swift` |
| Terminal | `ProjectRoute(id, ProjectTab.Terminal)`, `TerminalRoute` | `Features/Terminal`, `Core/Terminal` |
| Community | `CommunityRoute`, `CommunityPostRoute`, `PublicUserRoute` | `Features/Community`, `CommunityService.swift` |
| Account | `PlanRoute`, `AccountRoute` (the plan-limit dialog uses `PlanRoute`, else Settings > Account) | `Features/Plan`, `Features/Settings` |

The other project tabs (Deployments to Repository) open on d1v.ai until an area handles them.

## File ownership, so areas can be built in parallel

An area owns only:

- `src/D1V.Workbench/Cloud/Areas/<Area>/` — views; `<Area>Area.cs` is the registered stub to fill in
- `src/D1V.Workbench/Cloud/Areas/<Area>/Model/` — testable logic (no WinUI types; already compiled into the tests)
- `src/D1V.Core/Cloud/<Area>/` — its API models and client
- `src/D1V.Workbench/Strings/{en-US,zh-Hans}/Cloud<Area>.resw` — its strings (picked up by name; keys prefixed with the area)
- `tests/D1V.Core.Tests/Cloud<Area>*Tests.cs`, `tests/D1V.Workbench.Tests/Cloud<Area>*Tests.cs`

None of these need a change to a `.csproj`, to `CloudAreas`, to the routes or to the shell.
Shared files (`Cloud.resw`, the frame, `CloudRoute.cs`, `ShellWindow`) change only by agreement.
Two things would need that:

- A sidebar row for Terminal (the Mac has one): `ShellWindow.xaml` and `HighlightPage`.
- A new third-party package (a WebSocket client is in .NET; the terminal view is in
  `D1V.App/Terminal/TerminalView.cs`, so the Terminal area needs a factory passed through `CloudShell`).

## Not done yet

An offline copy of the project list across launches. On the project tabs: editing environment
variable examples and templates, database migrations, storage upload and download, payment
products, and repository file browsing are on d1v.ai. The Terminal has no sidebar row of its own
(a project's Terminal tab and `TerminalRoute` open it).
