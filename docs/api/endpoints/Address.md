# Address endpoints (buyer invoice address)

- **Controller:** `AddressController` — `MyHub.VideoHosting.API/Controllers/AddressController.cs:16`
- **Route prefix:** `/address` (`[Route("[controller]")]`, AddressController.cs:10; case-insensitive)
- **Class-level attributes:** `[ApiController]` (:11), `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (:15). Every action requires a valid `stac` JWT. No roles are required.
- **[RestrictOrigin]:** not used.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/address` | authenticated (JwtBearer) | Get the caller's invoice address |
| PUT | `/address` | authenticated (JwtBearer) | Create or update the caller's invoice address |

Implicit auth failure: missing, invalid or expired `stac` → **401** with an empty body (JwtBearer challenge).

---

### `GET /address`
- **Source:** `MyHub.VideoHosting.API/Controllers/AddressController.cs:26`
- **Auth:** authenticated (JwtBearer)
- **Params / body:** none. The user id comes from the JWT `nameid` claim (:28) and is lower-cased in the repository (`MyHub.VideoHosting.DAL/Repositories/AddressRepository.cs:37-38`).
- **Response 200:** `InvoiceAddressDto` (`MyHub.VideoHosting.DTOs/InvoiceAddressDto.cs:9`, extends `AddressDto`, `MyHub.VideoHosting.DTOs/AddressDto.cs:10`)

| field | type | nullable | notes |
|---|---|---|---|
| `id` | GUID | no | Address row id |
| `userId` | string | no | Owner, a lower-case AspNetUsers id |
| `firstName` | string | no | |
| `lastName` | string | no | |
| `street` | string | no | |
| `houseNo` | string | no | |
| `appartmentNo` | number (int) | yes | Spelled `appartmentNo` |
| `postCode` | string | no | |
| `city` | string | no | |
| `country` | string | no | |

- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | address exists | `InvoiceAddressDto` |
| 204 | no address for the user. The service returns `null` (AddressRepository.cs:39), and `Ok(null)` is written as 204 by the default no-content formatter. | empty |
| 401 | JwtBearer failure | empty |
| 401 | no `nameid` claim (:29), unreachable for API-minted tokens | ProblemDetails (`StatusCodeResult(401)` under `[ApiController]`) |
| 500 | unhandled | Production: ProblemDetails with status, generic title and traceId only (KAN-149, `Composition/ExceptionHandlingExtensions.cs`) |

- **Caching:** None set in code.
- **Example:**
```http
GET /address HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
```
```json
{
  "id": "5b0a7f0e-3c1d-4b8e-9d7e-2f6a1c0b9e11",
  "userId": "8e1f0c2a-6b7d-4e3f-a1b2-c3d4e5f60718",
  "firstName": "Jan",
  "lastName": "Kowalski",
  "street": "Długa",
  "houseNo": "12A",
  "appartmentNo": 4,
  "postCode": "00-001",
  "city": "Warszawa",
  "country": "Polska"
}
```

---

### `PUT /address`
- **Source:** `MyHub.VideoHosting.API/Controllers/AddressController.cs:35`
- **Auth:** authenticated (JwtBearer)
- **Body:** `InvoiceAddressDto` (JSON). Validation attributes are on `AddressDto` (AddressDto.cs:12-33). In addition, the DTOs project has `<Nullable>enable</Nullable>`, so under `[ApiController]` every **non-nullable reference property is implicitly required** (framework behaviour, **[UNVERIFIED at runtime]**).

| name | type | required | notes |
|---|---|---|---|
| `id` | GUID | no | **Decides create vs update** (see behaviour). Send your existing address's `id` (from `GET /address`) to update; omit it or send the empty GUID to create. Any other non-empty value → 404. |
| `userId` | string | implicitly yes **[UNVERIFIED]** | Ignored: it is overwritten with the caller's id (:40). Send a non-empty placeholder. Implicit `[Required]` rejects empty strings by default, so `""` would most likely 400 **[UNVERIFIED]**. |
| `firstName` | string | yes (implicit) | Regex `^[A-Za-z\sążźśćęłóńĄŻŹŚĆĘŁÓŃ]{3,}$` (:12). Latin plus Polish letters and spaces only, at least 3 characters. |
| `lastName` | string | yes (implicit) | Same regex (:15) |
| `street` | string | yes (`[Required]`) | 3-100 characters (:18-19) |
| `houseNo` | string | yes (implicit) | Regex `^[0-9]+[A-Za-z]?\/?[0-9]*[A-Za-z]?$` (:22) |
| `appartmentNo` | int | no | Regex `^(?!0+$)\d+$` applied to the number (:25), i.e. a positive integer |
| `postCode` | string | yes (implicit) | Polish format `XX-XXX` (:28) |
| `city` | string | yes (implicit) | Same letters regex (:31) |
| `country` | string | yes (implicit) | No format rule (:33) |

- **Behaviour** (`MyHub.VideoHosting.Services/AddressService.cs:26-44`):
  1. `userId` is forced to the caller's lower-cased id (AddressController.cs:40).
  2. Empty `id` → INSERT (AddressService.cs:32-35 → AddressRepository.cs:23-33).
  3. Non-empty `id` → the service loads that row (AddressService.cs:37 → AddressRepository.cs:46-50) and checks that its `UserId` equals the caller's id, case-insensitively (AddressService.cs:38).
     - Not found, or owned by another user → nothing is written, the service returns `0` and the controller answers **404** (AddressController.cs:42-43). The two cases are indistinguishable, so the response does not reveal whether an id exists (KAN-147).
     - Owned by the caller → UPDATE that row (AddressRepository.cs:52-78). All fields are overwritten. If nothing changed, it returns `1` without saving (:60-65).
- **Response 200:** a **JSON number** (`int`, rows affected: `1` normally). The `ActionResult<InvoiceAddressDto>` signature suggests a DTO, but `Ok(res)` returns the int from `UpsertAddress` (:41-44). Re-fetch with `GET /address` to read the stored address.
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | created or updated | number, e.g. `1` |
| 400 | model validation failed (regex, required) | ValidationProblemDetails (`errors` keyed by property) |
| 401 | JwtBearer failure | empty |
| 401 | no `nameid` (:38) | ProblemDetails |
| 404 | non-empty `id` that does not exist or belongs to another user (:42-43) | ProblemDetails (`NotFound()` under `[ApiController]`) |
| 500 | INSERT for a user who already has an address (unique index `IX_Addresses_UserId`, migration `20260701200239_Initial_Postgres.cs:382-386`; one-to-one, `AppDbContext.cs:77-81`). This happens when the client omits `id` on the second save. **[UNVERIFIED at runtime]** It surfaces as a `DbUpdateException`. | Production: ProblemDetails (status, generic title, traceId; KAN-149) |

- **Caching:** None set in code.
- **Example:**
```http
PUT /address HTTP/1.1
Host: api.example.com
Cookie: stac=eyJhbGciOi...
Content-Type: application/json

{
  "id": "5b0a7f0e-3c1d-4b8e-9d7e-2f6a1c0b9e11",
  "userId": "ignored",
  "firstName": "Jan",
  "lastName": "Kowalski",
  "street": "Długa",
  "houseNo": "12A",
  "appartmentNo": 4,
  "postCode": "00-001",
  "city": "Warszawa",
  "country": "Polska"
}
```
```json
1
```
- **Notes / quirks:**
  - **Ownership is checked on update (KAN-147).** Before KAN-147 the row to update was chosen solely by the body's `id` and its `UserId` was then set to the caller, so any authenticated user who knew another user's address `id` could overwrite it and take it over. The check is in `AddressService.UpsertAddress`, so it covers every caller of the service:
    - `PUT /address`: 404 (above).
    - Identity page `Account/Manage/ManageAddress` (its `Address.Id` is a client-controlled hidden field): 404 (`Areas/Identity/Pages/Account/Manage/ManageAddress.cshtml.cs:55-60`).
    - `POST /StripeCheckout/CreateSession` (`dto.Address.Id` comes from the body): the upsert result is not `1`, so the existing 400 response is returned (`Controllers/StripeCheckoutController.cs:93-98`).
  - A non-empty `id` that does not exist is now a 404. Before KAN-147 it fell through to INSERT. The SPA sends either the `id` from `GET /address` or the empty GUID, so it is unaffected.
  - The validation regexes assume Polish data (post code `XX-XXX`, Polish letters). Names with other diacritics, hyphens or apostrophes (for example `Anne-Marie`, `O'Neil`, `Müller`) are rejected.
