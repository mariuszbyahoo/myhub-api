# Merchant endpoints (seller / invoice-issuer company data)

- **Controller:** `MerchantController` — `MyHub.VideoHosting.API/Controllers/MerchantController.cs:13`
- **Route prefix:** `/merchant` (`[Route("[controller]")]`, MerchantController.cs:10; case-insensitive)
- **Class-level attributes:** `[ApiController]` (:11), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "Admin,admin,ADMIN")]` (:12). Both actions are **admin-only** via the JwtBearer (`stac`) scheme. The role claim minted for admins is `admin` (AuthController.cs:312; `RoleNames.Admin`, `MyHub.VideoHosting.Contracts/Authorization/RoleNames.cs:12`). The controller uses a role list, not the `RoleNames.AdminPolicy` policy.
- **[RestrictOrigin]:** not used.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/merchant` | role `admin` (JwtBearer) | Read the single merchant record |
| PUT | `/merchant` | role `admin` (JwtBearer) | Create or overwrite the single merchant record |

Implicit auth failures: no or invalid `stac` → **401**, empty body. Valid token without the admin role → **403**, empty body (JwtBearer forbid).

The merchant is a singleton. The repository always uses the first row of the `Merchant` table (`MyHub.VideoHosting.DAL/Repositories/MerchantRepository.cs:34`, :44).

---

### `GET /merchant`
- **Source:** `MyHub.VideoHosting.API/Controllers/MerchantController.cs:23`
- **Auth:** role `admin` (JwtBearer)
- **Params / body:** none
- **Response 200:** `MerchantDto` (`MyHub.VideoHosting.DTOs/MerchantDto.cs:10`)

| field | type | nullable | notes |
|---|---|---|---|
| `id` | number (int) | no | Row id |
| `companyName` | string | no | |
| `companyTaxId` | string | no | Tax id (NIP) |
| `street` | string | no | |
| `houseNo` | string | no | |
| `appartmentNo` | number (int) | yes | Spelled `appartmentNo` |
| `postCode` | string | no | |
| `city` | string | no | |
| `country` | string | no | |
| `isVATExempt` | boolean | no | Property `IsVATExempt`. The camelCase policy only lower-cases the first letter, so the wire name is `isVATExempt`. |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | merchant row exists | `MerchantDto` |
| 204 | no merchant configured yet (service returns `null`, MerchantRepository.cs:35) | empty |
| 401 / 403 | auth | empty |
| 500 | unhandled | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code.
- **Example:**
```http
GET /merchant HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{
  "id": 1,
  "companyName": "Example Studio Sp. z o.o.",
  "companyTaxId": "1234567890",
  "street": "Prosta",
  "houseNo": "5",
  "appartmentNo": null,
  "postCode": "00-850",
  "city": "Warszawa",
  "country": "Polska",
  "isVATExempt": false
}
```

---

### `PUT /merchant`
- **Source:** `MyHub.VideoHosting.API/Controllers/MerchantController.cs:31`
- **Auth:** role `admin` (JwtBearer)
- **Body:** `MerchantDto` (JSON). It is deserialized through its only public constructor (MerchantDto.cs:24); property names match case-insensitively. The DTOs project is `<Nullable>enable</Nullable>`, so the non-nullable string properties are implicitly required under `[ApiController]` (**[UNVERIFIED at runtime]**). There are no other validation attributes.

| name | type | required | notes |
|---|---|---|---|
| `id` | int | no | Ignored on both create and update (MerchantRepository.cs:22-30, :42-56) |
| `companyName` | string | yes (implicit) | |
| `companyTaxId` | string | yes (implicit) | No format check |
| `street` | string | yes (implicit) | |
| `houseNo` | string | yes (implicit) | |
| `appartmentNo` | int | no | |
| `postCode` | string | yes (implicit) | No format check |
| `city` | string | yes (implicit) | |
| `country` | string | yes (implicit) | |
| `isVATExempt` | bool | no | Defaults to `false` if omitted |

- **Behaviour:** `MerchantService.UpsertMerchant` (`MyHub.VideoHosting.Services/MerchantService.cs:26-32`). If there is no row, INSERT (MerchantRepository.cs:22-30). Otherwise overwrite every field of the first row (:42-56).
- **Response 200:** a **JSON number**, the `SaveChanges` count. `1` on insert or change; `0` when the submitted values equal the stored ones (EF detects no change).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | saved | number |
| 400 | body missing, malformed, or a required property is null | ValidationProblemDetails |
| 401 / 403 | auth | empty |
| 500 | unhandled | Production: ProblemDetails (status, generic title, traceId; KAN-149) |

- **Caching:** None set in code.
- **Example:**
```http
PUT /merchant HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{ "companyName": "Example Studio Sp. z o.o.", "companyTaxId": "1234567890", "street": "Prosta", "houseNo": "5", "appartmentNo": null, "postCode": "00-850", "city": "Warszawa", "country": "Polska", "isVATExempt": false }
```
```json
1
```
