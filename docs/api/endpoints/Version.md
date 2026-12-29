# Version (deploy verification)

- **Controller:** `VersionController` — `MyHub.VideoHosting.API/Controllers/VersionController.cs`
- **Route prefix:** `/version` (`VersionController.cs:13`)
- **Class-level attributes:** `[ApiController]` (`:14`), `[AllowAnonymous]` (`:15`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/version` | anonymous | Commit SHA, build time and assembly version of the running image |

---

### `GET /version`
- **Source:** `MyHub.VideoHosting.API/Controllers/VersionController.cs:19`
- **Auth:** anonymous.
- **Params / Body:** none.
- **Response:** `200`, an anonymous object (`VersionController.cs:33-38`):

  | Field | Type | Nullable | Notes |
  |---|---|---|---|
  | `commit` | string | no | Env var `COMMIT_SHA` (a CI build-arg). `"unknown"` when unset or blank (`:21-22`). |
  | `buildTime` | string (ISO-8601 round-trip `"o"`, UTC) | yes | Last-write time of the API assembly file (`:24-31`). `null` if the file cannot be located or read (errors are swallowed, `:31`). |
  | `version` | string | yes | `Assembly.GetName().Version` (`:37`). `MyHub.VideoHosting.API.csproj` sets no `<Version>`/`<AssemblyVersion>` and there is no `Directory.Build.props`, so this is the SDK default, `"1.0.0.0"`. It never changes between deploys, so use `commit` to identify a build. |

- **Status codes:** `200` (and `500` only on an unexpected exception outside the try block).
- **Caching:** None set in code.
- **Example:**
  ```http
  GET /version HTTP/1.1
  Host: api.example.com
  ```
  ```json
  { "commit": "a1b2c3d4e5f6", "buildTime": "2026-10-20T09:15:02.1234567Z", "version": "1.0.0.0" }
  ```
