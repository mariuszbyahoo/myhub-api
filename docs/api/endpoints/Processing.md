# Processing

- **Controller:** `ProcessingController` — `MyHub.VideoHosting.API/Controllers/ProcessingController.cs:25`
- **Route prefix:** `[Route("[controller]")]` → `/Processing` (`ProcessingController.cs:24`)
- **Class-level attributes:** `[ApiController]` (`:23`), `[Route("[controller]")]`. No class-level `[Authorize]`, no `[RestrictOrigin]`.

Upload entry to the transcode pipeline (creator/admin tooling). A source is stored in R2 under `sources/{jobId}/…`, a Hangfire job transcodes it to the HLS ladder under `videos/{jobId}/…` (ladder: see `Playback.md` → "Rendition ladder"), then creates the `VideoMetadata` row (the id clients use everywhere else, ≠ `jobId`).

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/Processing/upload` | **Identity cookie**, roles `admin,ADMIN,creator,CREATOR` | Deprecated multipart upload through the API |
| POST | `/Processing/presign` | JwtBearer, roles `admin,ADMIN,creator,CREATOR` | Get presigned R2 PUT URL(s) |
| POST | `/Processing/complete` | JwtBearer, roles `admin,ADMIN,creator,CREATOR` | Enqueue transcode after direct-to-R2 upload |
| POST | `/Processing/thumbnail/{videoId}` | **Identity cookie**, roles `admin,ADMIN,creator,CREATOR` | Replace a film's public poster |
| POST | `/Processing/duration-backfill` | JwtBearer, roles `admin,ADMIN` | Enqueue the one-off `DurationSeconds` backfill (KAN-157) |
| GET | `/Processing/{jobId}` | **Identity cookie**, roles `admin,ADMIN,creator,CREATOR` | Job status / progress |

Auth notes: Identity-cookie endpoints use `AuthSchemes.IdentityApplication` = `"Identity.Application"` (`MyHub.VideoHosting.API/Auth/AuthSchemes.cs`); that cookie is established by `/auth/isAuthenticated` from a valid `stac`. For non-HTML `Accept`, its challenge is a raw **401**/**403** with empty body (`Program.cs:482-496`); with `Accept: text/html` it **redirects** to the login/access-denied page. JwtBearer endpoints: 401 empty + `WWW-Authenticate: Bearer`; 403 empty. The `creator` role is only referenced as a literal in these attributes; it is not in `RoleNames` (`MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12-14`) **[UNVERIFIED whether any user is ever given it]**.

Upload rejections (`UploadRejected`, `:54-58`) use the validator's status code and body `{ "code": string, "message": string }`. Codes (`MyHub.VideoHosting.Contracts/Services/IUploadValidator.cs:11-19`) and conditions (`MyHub.VideoHosting.Services/Processing/UploadValidator.cs`):

| status | code | condition |
|---|---|---|
| 400 | `upload_extension_not_allowed` | extension not in allowlist (`:25-27`) |
| 400 | `upload_content_type_not_allowed` | declared MIME not allowed (`:32-34`) |
| 400 | `upload_size_required` | size null or ≤ 0 (`:38-40`) |
| 413 | `upload_file_too_large` | size > max (`:42-44`) |
| 400 | `upload_thumbnail_extension_not_allowed` | (`:53-55`) |
| 400 | `upload_thumbnail_content_type_not_allowed` | (`:57-59`) |
| 409 | `upload_storage_quota_exceeded` | sum of declared sizes of non-failed jobs + this > quota (`:64-75`; `MyHub.VideoHosting.DAL/Repositories/ProcessingRepository.cs:67-70`) |

Defaults (`MyHub.VideoHosting.Contracts/Infrastructure/UploadValidationOptions.cs:20-45`), overridable by `UPLOAD_*` env vars or `Upload:*` keys (`Program.cs:366-380`): extensions `mp4,mov,mkv,webm,avi,m4v`; content types `video/mp4,video/quicktime,video/x-matroska,video/webm,video/x-msvideo,video/x-m4v`; thumbnails `jpg,jpeg,png,webp` / `image/jpeg,image/png,image/webp`; max file 10 GiB; quota 500 GiB.

`videoFormat` parsing (`ParseFormat`, `:310-318`): `Enum.TryParse<VideoFormat>` ignoring case, else `TwoD`. `VideoFormat` (`MyHub.VideoHosting.Contracts/Infrastructure/Storage/VideoFormat.cs`): `TwoD`=0, `VR`=1. Accepted: `"TwoD"`, `"VR"`, `"0"`, `"1"`; anything unparseable (incl. `"2d"`) → `TwoD`. Quirk: a numeric string outside 0/1 (e.g. `"5"`) parses to an undefined enum value and is stored as-is; responses then show `"videoFormat":"5"`, and the job uses the 2D ladder.

`videoType`: free text, default `"Premium"`; exactly `"Free"` (case-insensitive) makes the resulting video public, anything else gated (`MyHub.VideoHosting.API/BackgroundJobs/VideoProcessingJob.cs:167`).

---

### `POST /Processing/upload` (deprecated)
- **Source:** `MyHub.VideoHosting.API/Controllers/ProcessingController.cs:67`
- **Auth:** `[Authorize(AuthenticationSchemes = AuthSchemes.IdentityApplication, Roles = "admin,ADMIN,creator,CREATOR")]` (`:65`); `[DisableRequestSizeLimit]` (`:66`).
- **Body:** `multipart/form-data`

| name | type | required | notes |
|---|---|---|---|
| file | file | yes | source video; empty → 400 `No file uploaded.` (`:83`) |
| title | string | yes (non-nullable → implicit required) | |
| description | string | yes (non-nullable → implicit required) | |
| length | string | no | free-text display length |
| videoType | string | no | default `Premium` (`:132`) |
| videoFormat | string | no | see parsing above |
| thumbnail | file | no | ≤ 5 MB (`:102-103`), jpg/png/webp |
| stereoMode | string | no | VR |
| screenType | string | no | VR |
| is3d | bool | no | VR default `true` when omitted (`:138`) |

- **Response 200:** anonymous object (`:147`): `{ "jobId": Guid, "status": "Queued", "videoFormat": "TwoD"|"VR" }` (status/format are **strings**).
- **Status codes:** 200; 400 plain string `No file uploaded.` / `Thumbnail must be 5MB or smaller.`; 400/409/413 `{code,message}`; 400 ValidationProblemDetails (missing `title`/`description`/`file`); 401/403 (Identity cookie, see above).
- **Caching:** None set in code.

### `POST /Processing/presign`
- **Source:** `ProcessingController.cs:159`
- **Auth:** JwtBearer, roles `admin,ADMIN,creator,CREATOR` (`:158`).
- **Body:** `PresignUploadRequestDto` — `MyHub.VideoHosting.DTOs/Processing/PresignedUploadDtos.cs:7`

| name | type | required | notes |
|---|---|---|---|
| fileName | string | yes | non-nullable → implicit required (missing/empty → ValidationProblemDetails) |
| contentType | string | no | default `video/mp4` (`:165`) |
| sizeBytes | long | yes | validated (`upload_size_required`) |
| videoFormat | string | no | |
| thumbnailFileName | string | no | when set, a second PUT URL is returned |
| thumbnailContentType | string | no | default `image/jpeg` (`:166`) |

- **Response 200:** `PresignUploadResponseDto` — `PresignedUploadDtos.cs:27`

| field | type | nullable | notes |
|---|---|---|---|
| jobId | Guid | no | new id |
| key | string | no | `sources/{jobId}/source{ext}` (server-chosen, `:176`) |
| url | string | no | R2 S3 SigV4 presigned **PUT**, valid 60 min (`:181`); PUT with the same `Content-Type` |
| videoFormat | string | no | `TwoD`/`VR` |
| thumbnailKey | string | yes | `sources/{jobId}/thumb{ext}` |
| thumbnailUrl | string | yes | presigned PUT, 60 min (`:192`) |

- **Status codes:** 200; 400 plain string `fileName is required` (`:161`, shadowed by validation); 400/409/413 `{code,message}` (`:167-170`); 400 ValidationProblemDetails; 401/403.
- **Caching:** None set in code.
- **Example:**

```http
POST /Processing/presign HTTP/1.1
Content-Type: application/json
Cookie: stac=eyJ...

{ "fileName": "lesson1.mp4", "contentType": "video/mp4", "sizeBytes": 734003200, "videoFormat": "TwoD" }
```
```json
{ "jobId": "9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d", "key": "sources/9b8a7c6d-1e2f-4a3b-8c9d-0e1f2a3b4c5d/source.mp4",
  "url": "https://<account>.r2.cloudflarestorage.com/<bucket>/sources/9b8a…/source.mp4?X-Amz-Algorithm=AWS4-HMAC-SHA256&…",
  "videoFormat": "TwoD", "thumbnailKey": null, "thumbnailUrl": null }
```

### `POST /Processing/complete`
- **Source:** `ProcessingController.cs:199`
- **Auth:** JwtBearer, roles `admin,ADMIN,creator,CREATOR` (`:198`).
- **Body:** `CompleteUploadRequestDto` — `PresignedUploadDtos.cs:41`

| name | type | required | notes |
|---|---|---|---|
| jobId | Guid | yes | from presign |
| key | string | yes | must start with `sources/{jobId}/` (`:205-206`) |
| fileName | string | no | |
| sizeBytes | long | yes | re-validated + quota (`:216-219`) |
| title, description, length, videoType, videoFormat | string | no | |
| thumbnailKey | string | no | must start with `sources/{jobId}/` (`:208-209`) |
| stereoMode, screenType | string | no | VR |
| is3d | bool | no | VR default true |

- **Response 200:** `{ "jobId", "status": "Queued", "videoFormat" }` (`:245`).
- **Status codes:** 200; 400 plain strings `jobId and key are required` (`:201-202`), `key does not match jobId`, `thumbnailKey does not match jobId`; 400/409/413 `{code,message}`; 400 ValidationProblemDetails; 401/403; 500 on duplicate `jobId` insert **[UNVERIFIED: expected DB key violation]**.
- **Notes:** does not verify the object actually exists in R2 nor that `jobId` came from `/presign` (any GUID with a matching key prefix is accepted). Quota counts declared sizes at `/complete`; `/presign` reserves nothing.
- **Caching:** None set in code.

### `POST /Processing/thumbnail/{videoId}`
- **Source:** `ProcessingController.cs:256`
- **Auth:** Identity cookie, roles `admin,ADMIN,creator,CREATOR` (`:255`).
- **Route params:** `videoId` Guid — the **VideoMetadata** id.
- **Body:** `multipart/form-data`, field `thumbnail` (file, required, ≤ 5 MB, `.jpg/.jpeg/.png/.webp`).
- **Behaviour:** ffmpeg-normalizes to JPEG and overwrites `thumbnails/{videoId}.jpg` (`:281`); sets `ThumbnailName` (`:283`). Poster URL is unchanged; the Worker's 5-min browser max-age governs freshness.
- **Response 200:** `{ "thumbnailName": "{videoId}.jpg" }` (`:286`).
- **Status codes:** 200; 400 plain strings `No thumbnail uploaded.` / `Thumbnail must be 5MB or smaller.` / `Thumbnail must be a JPG, PNG or WEBP image.` (`:258-262`); 404 ProblemDetails (`:265`); 500 plain string `Thumbnail processing failed.` (`:288-292`); 401/403.
- **Caching:** None set in code.

### `POST /Processing/duration-backfill`
- **Source:** `ProcessingController.cs` (`EnqueueDurationBackfill`); job: `MyHub.VideoHosting.API/BackgroundJobs/VideoDurationBackfillJob.cs`.
- **Auth:** JwtBearer, roles `admin,ADMIN`.
- **Body:** none.
- **Behaviour:** enqueues a Hangfire job that fills `VideoMetadata.DurationSeconds` for videos transcoded before the column existed (KAN-157). **Manual only** — nothing runs it on startup. Only rows with `DurationSeconds IS NULL` and an HLS master are touched, so re-triggering is safe; a second run over a backfilled library is a no-op. Per video, cheapest source first: (1) the lowest rung's HLS media playlist from `AvailableQualities` — the sum of its `#EXTINF` durations (requires `#EXT-X-ENDLIST`); (2) otherwise the retained source `sources/{jobId}/source.*`, downloaded to temp and ffprobe'd (`format=duration`, container header only — no decode, so no thread pools beyond the KAN-112 cap). Rows are processed sequentially and saved one by one. A video neither source resolves stays NULL and is retried by the next run. Hangfire `AutomaticRetry(0)` and `DisableConcurrentExecution`.
- **Response 202:** `{ "hangfireJobId": string }`. Counts (from playlist / from source / unresolved) are written to the API log when the job finishes.
- **Status codes:** 202; 401/403.
- **Caching:** None set in code.

New uploads do not need it: the transcode job ffprobes the source (`format=duration`) and persists `DurationSeconds` together with the rest of the metadata.

### `GET /Processing/{jobId}`
- **Source:** `ProcessingController.cs:303`
- **Auth:** Identity cookie, roles `admin,ADMIN,creator,CREATOR` (`:302`). No ownership check — any caller with the role can read any job.
- **Response 200:** anonymous object (`:307`)

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | job id |
| status | string | no | `Queued`, `Processing`, `Uploading`, `Completed`, `Failed` (`MyHub.VideoHosting.DAL/DAOs/ProcessingJob.cs:71-78`) |
| progressPercent | int | yes | |
| errorMessage | string | yes | |
| videoMetadataId | Guid | yes | set when completed — the id to use with `/Playback`, `/Blobs/getMetadata` |

- **Status codes:** 200; 404 ProblemDetails (`:306`); 401/403.
- **Caching:** None set in code.
- **Example:** `{ "id": "9b8a…", "status": "Processing", "progressPercent": 42, "errorMessage": null, "videoMetadataId": null }`
