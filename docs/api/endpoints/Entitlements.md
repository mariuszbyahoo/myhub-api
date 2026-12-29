# Entitlements endpoints (owned one-time purchases)

- **Controller:** `EntitlementsController` — `MyHub.VideoHosting.API/Controllers/EntitlementsController.cs:15`
- **Route prefix:** `/entitlements` (`[Route("[controller]")]`, EntitlementsController.cs:13; case-insensitive)
- **Class-level attributes:** `[ApiController]` (:14). There is no class-level `[Authorize]`; the single action carries its own.
- **[RestrictOrigin]:** not used.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/entitlements/mine` | authenticated (JwtBearer) | List the caller's lifetime entitlements (purchase history, including pending and withdrawn ones) |

---

### `GET /entitlements/mine`
- **Source:** `MyHub.VideoHosting.API/Controllers/EntitlementsController.cs:26`
- **Auth:** authenticated — `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (:25). No role is required.
- **Params / body:** none. The user id comes from the JWT `nameid` claim (:28). It is matched case-insensitively against `Entitlement.UserId` (`MyHub.VideoHosting.DAL/Repositories/EntitlementRepository.cs:137-139`).
- **Behaviour:** returns **all** of the caller's entitlements, newest first (`OrderByDescending(GrantedAtUtc)`, EntitlementRepository.cs:140). The list is deliberately unfiltered: pending (cooling-off) and withdrawn grants are included (:141-143). It is a history view, not an access check.
- **Response 200:** JSON array of `EntitlementInfo` (`MyHub.VideoHosting.Contracts/Payments/EntitlementInfo.cs:7`)

| field | type | nullable | notes |
|---|---|---|---|
| `id` | GUID | no | Entitlement id. This is the `entitlementId` for `POST /Users/OrderCancellation` (see Users.md). |
| `targetType` | **number** (enum `ContentTargetType`) | no | No `JsonConverter`, so it is serialized as a number. `0 = Video`, `1 = Collection` (`MyHub.VideoHosting.Contracts/Enums/ContentTargetType.cs:7-11`). |
| `targetId` | GUID | no | Id of the video or collection |
| `stripePriceId` | string | no | Stripe price the purchase used |
| `grantedAtUtc` | string (ISO 8601 date-time) | no | When the purchase was recorded |
| `accessFromUtc` | string (date-time) | yes | When access starts. It is in the future while the cooling-off window is open (EntitlementInfo.cs:15-17). |
| `withdrawnAtUtc` | string (date-time) | yes | Set once the buyer has withdrawn; `null` means active (EntitlementInfo.cs:19-21) |
| `canWithdraw` | boolean | no | Computed at serialization time: `CoolingOffPolicy.CanWithdraw(accessFromUtc, withdrawnAtUtc, UtcNow)` (EntitlementInfo.cs:40; `MyHub.VideoHosting.Contracts/Payments/CoolingOffPolicy.cs:133-134`). It is the same predicate that the withdraw endpoint enforces, so use it to show or hide the withdraw button. It is a snapshot and can go stale while the page is open. |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | authenticated | array (possibly `[]`) |
| 401 | missing, invalid or expired `stac` (JwtBearer) | empty |
| 401 | token without `nameid` (:29), unreachable for API-minted tokens | ProblemDetails |
| 500 | unhandled | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code.
- **Example:**
```http
GET /entitlements/mine HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
[
  {
    "id": "a3c1e2f4-5b6d-4e7f-8a9b-0c1d2e3f4a5b",
    "targetType": 0,
    "targetId": "11111111-2222-3333-4444-555555555555",
    "stripePriceId": "price_ABC123",
    "grantedAtUtc": "2026-10-20T10:15:00Z",
    "accessFromUtc": "2026-11-03T10:15:00Z",
    "withdrawnAtUtc": null,
    "canWithdraw": true
  }
]
```
- **Notes:** Do not use this list to decide playback access; access decisions are made server-side (EntitlementRepository.cs:141-143). The `Z` suffix on dates depends on the stored `DateTimeKind`. **[UNVERIFIED]**: Npgsql returns `timestamptz` values as UTC, but that has not been checked against this column's type.
