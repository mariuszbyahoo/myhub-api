# Client integration: how the ClientApp calls the MyHub API

Scope: the current `CreativeCookies.VideoHosting.ClientApp` repository, branch `main` (head `9301cf8`).
Paths prefixed `ClientApp/` are relative to that repository root. Paths prefixed `API/` are relative to
`MyHub.VideoHosting/MyHub.VideoHosting.API/` in this repository; other server paths are
relative to this repository root. Every statement below was checked against the cited line.

---

## 1. Stack

| Concern | Choice | Evidence |
|---|---|---|
| UI framework | React 18 (`react`, `react-dom` ^18.2.0), mounted with `createRoot` | `ClientApp/package.json:26-27`, `ClientApp/src/index.js:3,17` |
| Build tool | Create React App (`react-scripts` 5.0.1); `prebuild` stages brand assets, `postbuild` runs esbuild for the SSR islands | `ClientApp/package.json:31,38-46,58` |
| Router | `react-router-dom` ^6.10.0, `BrowserRouter` with `basename` from the `<base>` tag; routes are a plain array | `ClientApp/package.json:30`, `ClientApp/src/index.js:15,20`, `ClientApp/src/AppRoutes.js:65` |
| State | No state library. React Context only: `AuthProvider`, `PublicConfigProvider`, `BrandingProvider`, `AnnouncementsProvider` | `ClientApp/src/App.js:4-10,17-50` |
| HTTP client | Native `fetch` everywhere; one `XMLHttpRequest` for the direct-to-R2 upload (progress events). No axios. | `ClientApp/src/components/FilmUpload.js:139-144` |
| UI kit | MUI 5, Bootstrap 5 / reactstrap | `ClientApp/package.json:8-9,13,32` |
| Video | `hls.js` ^1.5.15 (the `plyr-react` dependency is not used by the player) | `ClientApp/package.json:16,25`, `ClientApp/src/components/Player.js:2` |
| Auth helpers | `crypto-js` (PKCE SHA-256), `jwt-decode`, `js-cookie` | `ClientApp/package.json:14,18,19` |
| i18n | `i18next` / `react-i18next` | `ClientApp/package.json:17,28` |
| Runtime image | `node:20-alpine` build stage, static files served by `nginx:alpine` | `ClientApp/Dockerfile:2,37-39` |

---

## 2. Configuration

### 2.1 Build-time variables (CRA `REACT_APP_*`)

All API and OAuth settings are inlined into the bundle at **build time**; there is no runtime config file.
The Dockerfile says so explicitly and passes them as build args (`ClientApp/Dockerfile:7-26`); the CI
workflow supplies them from GitHub Environment variables (`ClientApp/.github/workflows/deploy.yml:9,84-90`).

| Variable | Use | Evidence |
|---|---|---|
| `REACT_APP_API_ADDRESS` | API host **without scheme**; every call builds `https://${REACT_APP_API_ADDRESS}/...` | e.g. `ClientApp/src/components/Account/AuthContext.js:68`, `ClientApp/src/components/Admin/adminApi.js:4` |
| `REACT_APP_CLIENT_ID` | OAuth `client_id` (authorize, token, isAuthenticated) | `ClientApp/src/components/Account/AuthContext.js:50,68,245,260,307` |
| `REACT_APP_REDIRECT_URI` | OAuth `redirect_uri` (authorize and token exchange) | `ClientApp/src/components/Account/AuthContext.js:253,290` |
| `REACT_APP_STATE_COOKIE_NAME` | Name of the JS cookie holding OAuth `state` (Docker default `myhub_oauth_state`) | `ClientApp/Dockerfile:11`, `ClientApp/src/components/Account/AuthContext.js:302` |
| `REACT_APP_CODE_VERIFIER_COOKIE_NAME` | Name of the JS cookie holding the PKCE verifier (Docker default `myhub_pkce_verifier`) | `ClientApp/Dockerfile:12`, `ClientApp/src/components/Account/AuthContext.js:303-306` |
| `REACT_APP_BRAND_KEY` | Prebuild brand-asset staging only (default `myhub`) | `ClientApp/Dockerfile:16`, `ClientApp/scripts/stage-brand-assets.js:16` |
| `REACT_APP_BRAND_SITE_NAME`, `REACT_APP_BRAND_LOGO`, `REACT_APP_BRAND_LOGO_FALLBACK`, `REACT_APP_BRAND_ACCENT` | Optional static brand overrides | `ClientApp/src/branding/brand.js:8-12` |
| `REACT_APP_HOME_PAGE_URI`, `REACT_APP_CLIENT_SECRET` | Present in the committed `.env.*` files but **not referenced anywhere in `src/`** | `ClientApp/.env.production:5-6` (names only) |
| `PORT`, `HTTPS` | CRA dev server (HTTPS on a fixed port) | `ClientApp/.env.development:1-2` |

Committed env files: `.env`, `.env.development`, `.env.myhubTest`, `.env.production` are all tracked by git.

### 2.2 Environments and hostnames (from the committed env files)

| File | API host | SPA origin (redirect URI host) |
|---|---|---|
| `ClientApp/.env.development:3,5` | `localhost:7034` | `localhost:44495` |
| `ClientApp/.env.myhubTest:2,4` | `myhubtest.azurewebsites.net` | `myhubtestjs.azurewebsites.net` |
| `ClientApp/.env.production:2,4` | `api.myhub.com.pl` | `myhub.com.pl` |

The container build does not depend on these files: CI injects the values per branch (`main` -> production
environment / UK VPS, `dev` -> development environment / APAC VPS), `ClientApp/.github/workflows/deploy.yml:3-4,52,84-90`.
Those values live in GitHub, not in the repository.

### 2.3 nginx

`ClientApp/nginx.conf` does **not** proxy the API. The SPA calls the API cross-origin with absolute URLs
(section 3). nginx does three things:

- SPA fallback: unknown paths -> `index.html` (`ClientApp/nginx.conf:13-15`).
- SSI on `index.html` only (`ClientApp/nginx.conf:19-24`): `ClientApp/public/index.html:31` includes
  `/__entry-notice`, an `internal` location proxied to `http://api:8080/entry-notice/fragment` on the Docker
  network, forwarding `Cookie` and `Accept-Language`, 1 s timeouts, fail-open to an empty body
  (`ClientApp/nginx.conf:27-48`). Resolution uses Docker DNS per request (`ClientApp/nginx.conf:9-10,29`).
- Long cache for `/static/` (`ClientApp/nginx.conf:51-54`).

### 2.4 Islands

`ClientApp/islands/video-showcase.tsx` is a framework-free player built by esbuild into `build/islands/`
(`ClientApp/scripts/build-islands.js:15-22`) and mounted into API-rendered SSR marketing pages. It reads its
API base at **runtime** from the host element's `data-playback-base` attribute
(`ClientApp/islands/video-showcase.tsx:5-8,105`), not from `REACT_APP_*`. It lazy-loads hls.js from
`/islands/hls.min.js` (`ClientApp/islands/video-showcase.tsx:21-31`, staged by `ClientApp/scripts/build-islands.js:25-26`).

---

## 3. Service / fetch layer

### 3.1 Shape

There is no single API client. Each component builds its own URL from `process.env.REACT_APP_API_ADDRESS`
and calls `fetch` directly. Three shared helpers exist, each used by a minority of calls:

| Helper | Behaviour | Evidence |
|---|---|---|
| `useAuthFetch()` | Forces `credentials: "include"`; on 401 calls `refreshTokens(false)` once and retries; on `"LoginAgain"` navigates to `/logout` and returns `null` | `ClientApp/src/components/Helpers/useAuthFetch.js:8-25` |
| `fetchJson()` | `credentials: "include"` by default, 10 s abort timeout, throws on non-2xx, returns parsed JSON. **No 401 refresh.** | `ClientApp/src/components/Helpers/fetchJson.js:8-24` |
| `adminApi.request()` | `credentials: "include"`, throws an `Error` carrying `status`, `code` and parsed `body` from the server's JSON; 204 -> `null`. **No 401 refresh.** | `ClientApp/src/components/Admin/adminApi.js:6-35` |

Other modules hand-roll the same 401 -> refresh -> retry-once pattern locally: `Comments.fetchWithRefresh`
(`ClientApp/src/components/Comments.js:50-61`), `Player` (`ClientApp/src/components/Player.js:257-261,296-302`),
`FilmEditor` (`ClientApp/src/components/FilmEditor.js:109-116,161-164`), `FilmUpload`
(`ClientApp/src/components/FilmUpload.js:208-212,259-263`), `UsersList` (`ClientApp/src/components/UsersList.js:44-50`),
and the Regulations / Privacy Policy editors, which also treat **400** as a refresh trigger
(`ClientApp/src/components/PrivacyPolicy/PrivacyPolicyEditorComponent.js:90-99`).

### 3.2 Credentials and headers

- Authentication is purely cookie-based. No request sets an `Authorization` header and nothing is kept in
  `localStorage` / `sessionStorage` (a repository-wide search of `src/` and `islands/` finds no such usage).
  The comment at `ClientApp/src/components/Comments.js:18-20` states the design.
- Most authenticated calls pass `credentials: "include"`. Several public reads omit it (for example
  `ClientApp/src/components/Player.js:202-204`, `ClientApp/src/components/MyHub/MyHubShell.js:119,132`,
  `ClientApp/src/components/Comments.js:95`, `ClientApp/src/components/Stripe/Subscribe/SubscribeComponent.js:68-69`).
  The island deliberately calls anonymously with `mode: "cors"` (`ClientApp/islands/video-showcase.tsx:39-40`).
- JSON bodies set `Content-Type: application/json` per call (e.g. `ClientApp/src/components/Comments.js:112`,
  `ClientApp/src/components/Admin/adminApi.js:71`). The token endpoint is form-encoded
  (`ClientApp/src/components/Account/AuthContext.js:143-147`). Thumbnail replacement uses `FormData`
  (`ClientApp/src/components/FilmEditor.js:149-153`).

### 3.3 Error handling (summary)

Inconsistent by module. Patterns found:
- Throw-and-render-message: `fetchJson`, `adminApi`, `Comments`.
- Silent swallow: `AnnouncementsContext` by design (`ClientApp/src/components/Announcements/AnnouncementsContext.js:124-131`),
  `BuyButton` / `MyHubPremiumTile` checkout (`ClientApp/src/components/Payments/BuyButton.js:118-126`,
  `ClientApp/src/components/Library/MyHubPremiumTile.js:90-98`), `AboutEditorComponent` save
  (`ClientApp/src/components/About/AboutEditorComponent.js:88-93`).
- Navigate to `/logout` on **any** unexpected status (not only auth failures): `Player.fetchPlaybackUrl`
  (`ClientApp/src/components/Player.js:306-307`), `FilmEditor.getMetadata` (`ClientApp/src/components/FilmEditor.js:64-65`),
  Regulations / Privacy Policy editors (`ClientApp/src/components/PrivacyPolicy/PrivacyPolicyEditorComponent.js:100-102`).
  `/logout` renders a "session expired" dialog that sends the browser to the API logout page
  (`ClientApp/src/components/Account/LogoutComponent.js:47-55`).

### 3.4 Call table

Columns: client function / site -> HTTP method + API route -> file:line. "Refresh" marks calls that retry
once through `refreshTokens` on 401. Routes are written as the client builds them (casing as in source).

#### Auth and account

> **Removed in KAN-250:** every `/Identity/Account/*` route below now answers 404 (only the three old email links redirect to the SPA for a transition period, KAN-251). A ClientApp built with
> `REACT_APP_ACCOUNT_UI=spa` uses its own `/account/*` pages over the `/account` JSON API ([auth.md](auth.md), section 7)
> and `POST /account/logout`; the rows describe the older build that navigated to the API host.

| Client function | Method + route | Refresh | Location |
|---|---|---|---|
| `AuthProvider.checkAuthentication` | GET `/auth/isAuthenticated?clientId=` | n/a | `ClientApp/src/components/Account/AuthContext.js:67-72` |
| `AuthProvider.fetchAccessToken` (code and refresh grants) | POST `/auth/token` (form) | n/a | `ClientApp/src/components/Account/AuthContext.js:140-150` |
| `AuthProvider.checkStripeAccountStatus` (admins) | GET `/stripeAccounts/IsSetUp` | no | `ClientApp/src/components/Account/AuthContext.js:106-111` |
| `AuthProvider.setSubscriptionDates` | GET `/Users/SubscriptionDates` | no | `ClientApp/src/components/Account/AuthContext.js:194-199` |
| `AuthProvider.login` | browser navigation GET `/auth/authorize?...` | n/a | `ClientApp/src/components/Account/AuthContext.js:307-309` |
| `AuthProvider.logout` | browser navigation GET `/identity/account/logout?returnPath=` | n/a | `ClientApp/src/components/Account/AuthContext.js:286` |
| Stripe onboarding redirect | navigation `/Identity/Account/StripeOnboarding` | n/a | `ClientApp/src/components/Account/AuthContext.js:118` |
| `RegisterComponent` and gate CTAs | navigation `/identity/account/register` | n/a | `ClientApp/src/components/Account/Register.js:6,13` |
| Shell "manage account" link | navigation `/Identity/Account/Manage` | n/a | `ClientApp/src/components/MyHub/MyHubShell.js:107` |
| Shell / `LogoutLink` logout anchors | navigation `/identity/account/logout` | n/a | `ClientApp/src/components/MyHub/MyHubShell.js:383`, `ClientApp/src/components/Account/LogoutLink.js:54` |
| `DisplayNameField` load / save | GET, PUT `/api/profile/display-name` | no | `ClientApp/src/components/Account/DisplayNameField.js:34,54-56` |

#### Catalogue, player, comments

| Client function | Method + route | Refresh | Location |
|---|---|---|---|
| `MyHubLibraryHome.loadFilms` (`fetchJson`) | GET `/blobs/films?search=&pageNumber=1&pageSize=24` | no | `ClientApp/src/components/Library/MyHubLibraryHome.js:47-49` |
| `MyHubLibraryHome.confirmDelete` (`authFetch`) | DELETE `/blobs/deleteVideo?Id=` | yes | `ClientApp/src/components/Library/MyHubLibraryHome.js:76-79` |
| `MyHubLibraryHome.togglePromo` (`authFetch`) | PUT `/Films/{id}/promo` | yes | `ClientApp/src/components/Library/MyHubLibraryHome.js:93-96` |
| `useFeaturedShelf.reload` | GET `/Films/featured` | no | `ClientApp/src/components/Library/useFeaturedShelf.js:18,22` |
| `useFeaturedShelf.toggleFeatured` (`authFetch`) | DELETE `/Films/featured/{id}` / POST `/Films/featured` | yes | `ClientApp/src/components/Library/useFeaturedShelf.js:50-56` |
| `useFeaturedShelf.moveFeatured` (`authFetch`) | PUT `/Films/featured/order` | yes | `ClientApp/src/components/Library/useFeaturedShelf.js:75-79` |
| `MarketingRow` load | GET `/Blobs/marketingFilms?search=&pageNumber=1&pageSize=100` | no | `ClientApp/src/components/Library/MarketingRow.js:27-29` |
| `MarketingRow` unpromo / delete | PUT `/Films/{id}/promo`, DELETE `/blobs/deleteVideo?Id=` | no | `ClientApp/src/components/Library/MarketingRow.js:51-53,69-71` |
| `useViewerCapabilities` | GET `/Entitlements/mine` | no | `ClientApp/src/components/Library/useViewerCapabilities.js:22-25` |
| `MyHubPremiumTile.startCheckout` | GET `/ContentPrices/for?targetType=0&targetId=`, then POST `/StripeCheckout/CreateContentSession` | no | `ClientApp/src/components/Library/MyHubPremiumTile.js:72-89` |
| `MyContentSection` (`fetchJson`) | GET `/Collections/{id}`, GET `/blobs/getMetadata?Id=` | no | `ClientApp/src/components/Library/MyContentSection.js:54,69` |
| `Player.fetchPlayerData` | GET `/blobs/getMetadata?Id=` (no credentials) | no | `ClientApp/src/components/Player.js:202-204` |
| `Player.fetchPlaybackUrl` | GET `/Playback/{id}` | yes | `ClientApp/src/components/Player.js:284-302` |
| `Player.fetchDeoVRLaunch` | GET `/api/videos/{id}/deovr-launch` | yes | `ClientApp/src/components/Player.js:251-261` |
| Player "up next" rail (rendering disabled, fetch still runs) | GET `/blobs/films?search=&pageNumber=1&pageSize=8` | no | `ClientApp/src/components/Player.js:23,73-80` |
| `Comments.fetchComments` | GET `/api/comments?videoId=` | **no** | `ClientApp/src/components/Comments.js:66-74` |
| `Comments` global flag | GET `/api/comments/settings` (no credentials) | no | `ClientApp/src/components/Comments.js:95` |
| `Comments.submit` | POST `/api/comments` | yes | `ClientApp/src/components/Comments.js:131-136` |
| `Comments.reportComment` | POST `/api/comments/{id}/report` | yes | `ClientApp/src/components/Comments.js:109-114` |
| `Comments.deleteComment` | DELETE `/api/comments/{id}` | yes | `ClientApp/src/components/Comments.js:159-162` |
| `CollectionsCatalog` (`fetchJson`) | GET `/Collections` | no | `ClientApp/src/components/Collections/CollectionsCatalog.js:26` |
| `CollectionPage` | GET `/Collections/{id}` | no | `ClientApp/src/components/Collections/CollectionPage.js:23-25` |
| `MyContentPage` (`fetchJson`) | GET `/Entitlements/mine`, GET `/Collections` | no | `ClientApp/src/components/Payments/MyContentPage.js:22,32` |
| Shell nav | GET `/pages/nav`, GET `/Collections` (no credentials) | no | `ClientApp/src/components/MyHub/MyHubShell.js:119,132` |
| Island `play()` | GET `{data-playback-base}/Playback/{id}` (anonymous, CORS) | no | `ClientApp/islands/video-showcase.tsx:40` |

#### Content pages, legal pages, settings, announcements

| Client function | Method + route | Refresh | Location |
|---|---|---|---|
| `PublicConfigProvider.load` | GET `/Settings/public` | no | `ClientApp/src/components/Config/PublicConfigContext.js:24-27` |
| `AboutComponent` | GET `/About` | no | `ClientApp/src/components/About/AboutComponent.js:18-19` |
| `AboutEditorComponent` load / save | GET, PUT `/About` | **no** | `ClientApp/src/components/About/AboutEditorComponent.js:47-48,77-80` |
| `PromoCarousel` | GET `/About/promos`, PUT `/Films/{id}/promo`, PUT `/About/promos/order` | no | `ClientApp/src/components/About/PromoCarousel.js:76,99-100,120-121` |
| `VideoShowcaseSection` | GET `/About/promos` | no | `ClientApp/src/components/Pages/render/VideoShowcaseSection.js:16` |
| `PageView` | GET `/pages/{slug}/doc` | no | `ClientApp/src/components/Pages/render/PageView.js:25` |
| `PagesAdmin` | GET `/admin/pages/promo-films`; GET, PUT `/admin/pages/{slug}/draft`; PATCH `/admin/pages/{slug}/meta`; POST `/admin/pages/{slug}/publish`; GET, POST `/admin/pages`; DELETE `/admin/pages/{slug}`; preview opens `/admin/pages/{slug}/preview` | no | `ClientApp/src/components/Pages/PagesAdmin.js:182,451,490-491,504-505,521-529,539,634,645-646,663` |
| `RegulationsComponent` / `PrivacyPolicyComponent` | GET `/regulations/regulations`, GET `/regulations/privacyPolicy` | no | `ClientApp/src/components/Regulations/RegulationsComponent.js:17-18`, `ClientApp/src/components/PrivacyPolicy/PrivacyPolicyComponent.js:17-18` |
| Regulations / Privacy Policy editors | GET, PUT same routes | yes (on 401 **or 400**) | `ClientApp/src/components/Regulations/RegulationsEditorComponent.js:44-45,76-77,90-99`, `ClientApp/src/components/PrivacyPolicy/PrivacyPolicyEditorComponent.js:44-45,76-79,90-99` |
| `AnnouncementsContext.load` | GET `/api/announcements/active?lang=` | no (by design) | `ClientApp/src/components/Announcements/AnnouncementsContext.js:121-123` |
| `AnnouncementsContext.loadHistory` | GET `/api/announcements/history?cursor=&lang=` | no (by design) | `ClientApp/src/components/Announcements/AnnouncementsContext.js:147-150` |
| `AnnouncementsContext` dismiss | POST `/api/announcements/{id}/dismiss` | no (by design) | `ClientApp/src/components/Announcements/AnnouncementsContext.js:215-218` |

#### Admin (`adminApi`, all via `request()`; none refresh)

| Function | Method + route | Location |
|---|---|---|
| `getCommentsSettings` / `setCommentsEnabled` | GET / PUT `/api/comments/settings` | `ClientApp/src/components/Admin/adminApi.js:44,68-73` |
| `setVideoCommentsEnabled` | PUT `/api/comments/video/{id}/enabled` | `ClientApp/src/components/Admin/adminApi.js:74-79` |
| `getVideos` (paginates on `hasMore`) | GET `/blobs/films?search=&pageNumber=N&pageSize=100` | `ClientApp/src/components/Admin/adminApi.js:53-64` |
| `getVideoMeta` | GET `/blobs/getMetadata?Id=` | `ClientApp/src/components/Admin/adminApi.js:67` |
| `getModerationStatus` | GET `/api/admin/moderation/status` | `ClientApp/src/components/Admin/adminApi.js:81` |
| `setModerationApiKey` / `removeModerationApiKey` | PUT / DELETE `/api/admin/moderation/api-key` | `ClientApp/src/components/Admin/adminApi.js:91-99` |
| `getReports` | GET `/api/comments/reports` | `ClientApp/src/components/Admin/adminApi.js:101` |
| `dismissReports` | POST `/api/comments/reports/{commentId}/dismiss` | `ClientApp/src/components/Admin/adminApi.js:102-103` |
| `deleteComment` | DELETE `/api/comments/{commentId}` | `ClientApp/src/components/Admin/adminApi.js:104-105` |
| `getCollections` / `getCollection` | GET `/Collections`, GET `/Collections/{id}` | `ClientApp/src/components/Admin/adminApi.js:111-112` |
| `createCollection` / `renameCollection` / `deleteCollection` | POST `/Collections`, PUT / DELETE `/Collections/{id}` | `ClientApp/src/components/Admin/adminApi.js:113-126` |
| `assignVideoToCollection` / `unassignVideoFromCollection` | POST / DELETE `/Collections/{id}/videos/{videoId}` | `ClientApp/src/components/Admin/adminApi.js:127-130` |
| `setCollectionPrice` / `removeCollectionPrice` | PUT / DELETE `/Collections/{id}/price` | `ClientApp/src/components/Admin/adminApi.js:132-139` |
| `getSettings` / `updateSettings` (full replace) | GET / PUT `/Settings` | `ClientApp/src/components/Admin/adminApi.js:146-152` |
| `getAnnouncements` / `createAnnouncement` | GET / POST `/api/admin/announcements` | `ClientApp/src/components/Admin/adminApi.js:171-177` |
| `updateAnnouncement` / `deleteAnnouncement` | PUT / DELETE `/api/admin/announcements/{id}` | `ClientApp/src/components/Admin/adminApi.js:178-185` |

#### Creator tools, payments, users

| Client function | Method + route | Refresh | Location |
|---|---|---|---|
| `FilmUpload` mount | proactive `refreshTokens(false)` (POST `/auth/token`) | n/a | `ClientApp/src/components/FilmUpload.js:68-74` |
| `FilmUpload.startUpload` | POST `/Processing/presign` | yes | `ClientApp/src/components/FilmUpload.js:202-212` |
| `FilmUpload.putToR2` | XHR PUT to the presigned R2 URL returned by presign (not the API) | n/a | `ClientApp/src/components/FilmUpload.js:139-144,218-222` |
| `FilmUpload.completeUpload` | POST `/Processing/complete` | yes (once) | `ClientApp/src/components/FilmUpload.js:251-263` |
| `FilmUpload.pollJob` | GET `/Processing/{jobId}` every 2.5 s | partial (see bugs) | `ClientApp/src/components/FilmUpload.js:269-285` |
| `FilmEditor.getMetadata` | GET `/Blobs/getMetadata?id=` | no | `ClientApp/src/components/FilmEditor.js:52-57` |
| `FilmEditor.sendEditRequest` | PATCH `/Blobs/editMetadata` | yes | `ClientApp/src/components/FilmEditor.js:91-116` |
| `FilmEditor.replaceThumbnailHandler` | POST `/Processing/thumbnail/{id}` (multipart) | yes | `ClientApp/src/components/FilmEditor.js:151-165` |
| `AccessControl` | PUT `/Films/{id}/access` | no | `ClientApp/src/components/AccessControl.js:60-65` |
| `BuyButton` price lookup | GET `/ContentPrices/for?targetType=&targetId=` | no | `ClientApp/src/components/Payments/BuyButton.js:49-51` |
| `BuyButton.startCheckout` | POST `/StripeCheckout/CreateContentSession` | no | `ClientApp/src/components/Payments/BuyButton.js:107-117` |
| `SubscribeComponent` | GET `/Address`; GET `/StripeProducts/FetchSubscriptionPlan` (no credentials); POST `/StripeCheckout/CreateSession` | no | `ClientApp/src/components/Stripe/Subscribe/SubscribeComponent.js:55-60,68-69,399-406` |
| `SuccessComponent` | GET `/Entitlements/mine`; POST `/Users/OrderCancellation`; GET `/Users/IsASubscriber`; GET `/Users/SubscriptionDates`; GET `/StripeCheckout/Status?sessionId=`; proactive refresh after payment | n/a | `ClientApp/src/components/Stripe/Subscribe/SuccessComponent.js:77,99-101,234,238,262-263,136,292` |
| `StripeProductsDashboard` | GET `/Merchant`; GET `/StripeProducts/FetchSubscriptionPlan`; GET `/StripeProducts/GetAllPrices?productId=`; PUT `/StripeProducts/TogglePriceState?priceId=`; PUT `/Merchant` | no | `ClientApp/src/components/Stripe/Dashboard/StripeProductsDashboard.js:44,54,79,101-103,120-125` |
| `ProductUpsertForm` | POST `/StripeProducts/UpsertSubscriptionPlan` | no | `ClientApp/src/components/Stripe/Dashboard/ProductUpsertForm.js:56-62` |
| `PriceCreationForm` / `PremiumPriceControl` | POST `/StripeProducts/CreateStripePrice`; GET `/StripeProducts/FetchSubscriptionPlan` | no | `ClientApp/src/components/Stripe/Dashboard/PriceCreationForm.js:43-50`, `ClientApp/src/components/Stripe/PremiumPriceControl.js:16,31-34` |
| `UsersList` | GET `/users?pageNumber=&pageSize=&search=&role=` | yes | `ClientApp/src/components/UsersList.js:30-50` |
| `UsersList` exports | GET `/users/GetAllUsersJson`, GET `/users/GetAllUsersExcel` | no | `ClientApp/src/components/UsersList.js:83-84,116-117` |

---

## 4. Authentication

### 4.1 Login initiation (Authorization Code + PKCE)

`AuthProvider.login(path)` (`ClientApp/src/components/Account/AuthContext.js:289-310`):

1. Generates a PKCE pair via `generateCodeChallenge()` (`ClientApp/src/components/Account/AuthContext.js:294`).
   - Verifier: 43 characters from `[A-Za-z0-9]` produced by `Math.random()`
     (`ClientApp/src/components/Account/authHelper.js:3-11,14`).
   - Challenge: `BASE64URL(SHA256(verifier))` via crypto-js, method `S256`
     (`ClientApp/src/components/Account/authHelper.js:15-20`, `ClientApp/src/components/Account/AuthContext.js:292`).
2. Builds `state`: `"{returnPath}|{4 random chars}"` when a return path is given, otherwise 32 random chars
   (`ClientApp/src/components/Account/AuthContext.js:295-297`).
3. Stores **both state and verifier in JavaScript-readable cookies** (not sessionStorage/localStorage):
   `setAuthCookie` writes `name=value; expires=+600 s; path=/; Secure; SameSite=Lax` and, necessarily,
   no `HttpOnly` (`ClientApp/src/components/Account/authHelper.js:40-49`, called at
   `ClientApp/src/components/Account/AuthContext.js:302-306`).
4. Navigates to `https://{API}/auth/authorize?client_id&redirect_uri&response_type=code&state&code_challenge&code_challenge_method=S256`
   (`ClientApp/src/components/Account/AuthContext.js:307-309`).

Entry points: header "Login" (`ClientApp/src/components/Account/Login.js:17-21`), `/login` route which calls
`login("/library")` on mount (`ClientApp/src/components/Account/LoginLanding.js:12-13`), protected routes
(`ClientApp/src/components/Routes/ProtectedComponent.js:29-30`), player gates
(`ClientApp/src/components/Player.js:379,411`).

### 4.2 Callback and token exchange

Route `sign-in-landing` (`ClientApp/src/AppRoutes.js:442`) renders `SignInLandingComponent`:

- Reads `code`, `state`, `error` from the query string (`ClientApp/src/components/Account/SignInLandingComponent.js:28-31`).
- Compares `state` with the state cookie; on mismatch or missing cookie it restarts `login()` without a return
  path (`ClientApp/src/components/Account/SignInLandingComponent.js:10,17-24`).
- On match, reads the verifier cookie and calls `requestAccessToken(code, verifier)`
  (`ClientApp/src/components/Account/SignInLandingComponent.js:35-40`).

`requestAccessToken` POSTs form-encoded `grant_type=authorization_code, code, redirect_uri, client_id,
code_verifier` to `/auth/token` with `credentials: "include"` (`ClientApp/src/components/Account/AuthContext.js:251-264,140-150`).
No client secret is sent. On 200 the client decodes `access_token` from the JSON body with `jwt-decode`
only to read `email` and `role` into React state (`ClientApp/src/components/Account/AuthContext.js:152-158`),
reads the return path from the state cookie, navigates there (default `/library`) and deletes the state
cookie (`ClientApp/src/components/Account/AuthContext.js:159-177`). The verifier cookie is not deleted after
use; it expires after 10 minutes.

### 4.3 Where the tokens live

The API sets both tokens as cookies on `/auth/token`: `stac` (access JWT, cookie lifetime 1 h) and `ltrt`
(refresh token, 8 h), both `HttpOnly; Secure; SameSite=Lax` (`API/Auth/TokenCookies.cs`).
The JWT itself also expires after 1 h (`MyHub.VideoHosting.Services/OAuth/JwtGenerator.cs:30`).
JwtBearer reads the token from the `stac` cookie (`API/Program.cs:462-467`). The SPA never stores either
token; it only keeps `isAuthenticated`, `userEmail`, `userRole` in React state
(`ClientApp/src/components/Account/AuthContext.js:39-47`).

### 4.4 Session hydration: `/auth/isAuthenticated`

On every full page load `AuthProvider` calls `GET /auth/isAuthenticated?clientId=` with credentials
(`ClientApp/src/components/Account/AuthContext.js:62-95`), sets email/role/flag from the response, then
loads Stripe status for admins or subscription dates for other roles (`ClientApp/src/components/Account/AuthContext.js:80-84`).
`authResolved` flips in `finally` (`ClientApp/src/components/Account/AuthContext.js:90`); `RootRedirect`
waits on it (`ClientApp/src/AppRoutes.js:56-61`), `ProtectedComponent` does not (section 7).

Server side (since KAN-151): the endpoint is a side-effect-free probe. Absent, unreadable or expired `stac`
→ `isAuthenticated: false`, with no inline refresh and no cookie deleted, so `ltrt` stays valid
(`API/Controllers/AuthController.cs:108-114,141-149`). The client must then call the refresh grant itself
(`POST /auth/token grant_type=refresh_token`) — the client side of this is S9 (client auth module); the
current `AuthContext.js` does not do it yet. Before KAN-151 the API refreshed inline for an expired `stac`
and deleted both cookies for an absent one.

### 4.5 Refresh

`refreshTokens(logsOut = true)` POSTs `grant_type=refresh_token&client_id=` to `/auth/token`; the refresh token
travels only as the `ltrt` cookie (`ClientApp/src/components/Account/AuthContext.js:242-249`). Server-side
the refresh token is rotated, and issuing a new one deletes **all** of the user's refresh tokens
(`MyHub.VideoHosting.Services/OAuth/RefreshTokenService.cs:18-24`). A 400 from `/auth/token`
returns the sentinel `"LoginAgain"` (and, if `logsOut`, sends the browser to logout); every caller in the app
passes `logsOut=false` (`ClientApp/src/components/Account/AuthContext.js:178-183`).

There is no global interceptor and no single-flight guard: each caller decides. Which calls retry on 401 is
listed in the "Refresh" column of section 3.4. Calls that do **not** retry include all of `adminApi`, all
`fetchJson` users, `AboutEditorComponent`, `AccessControl`, `PromoCarousel`, `MarketingRow`, `PagesAdmin`,
`DisplayNameField`, Stripe dashboard/forms, `BuyButton`, `MyHubPremiumTile`, `SubscribeComponent`, and the
comments list read. Announcements are excluded on purpose
(`ClientApp/src/components/Announcements/AnnouncementsContext.js:37-40`).

Proactive refreshes: on mounting the upload page (`ClientApp/src/components/FilmUpload.js:68-74`) and after a
successful checkout so new role claims are picked up (`ClientApp/src/components/Stripe/Subscribe/SuccessComponent.js:136,292`).

### 4.6 Logout

> **Removed in KAN-250:** every `/Identity/Account/*` route below now answers 404 (only the three old email links redirect to the SPA for a transition period, KAN-251). A ClientApp built with
> `REACT_APP_ACCOUNT_UI=spa` uses its own `/account/*` pages over the `/account` JSON API ([auth.md](auth.md), section 7)
> and `POST /account/logout`; the list describes the older build that navigated to the API host.

- User-initiated: plain anchors to `GET /identity/account/logout` (`ClientApp/src/components/MyHub/MyHubShell.js:383`,
  `ClientApp/src/components/Account/LogoutLink.js:53-57`; the `handleLogout` handler there is commented out).
- Programmatic: `logout(path)` clears React state and navigates to `/identity/account/logout?returnPath=`
  (`ClientApp/src/components/Account/AuthContext.js:277-287`). Used by the `/logout` "session expired" page
  (`ClientApp/src/components/Account/LogoutComponent.js:52-55`).
- Server: the Razor page revokes the refresh token, deletes `ltrt` and `stac`, and redirects to the client
  URL plus `returnPath` (`API/Areas/Identity/Pages/Account/Logout.cshtml.cs:30-71`).

---

## 5. Player

- **Metadata:** `GET /blobs/getMetadata?Id=` without credentials; sets title, sanitized description
  (DOMPurify), collection id, per-video `commentsEnabled` (`ClientApp/src/components/Player.js:200-221`).
- **VR / DeoVR:** a film is VR when `screenType` is set or `is3d` is non-null
  (`ClientApp/src/components/Player.js:225`). VR films are not played in the browser; the client calls
  `GET /api/videos/{id}/deovr-launch` (refresh on 401) and receives `{ deeplinkUrl, deovrJsonUrl }`
  (`ClientApp/src/components/Player.js:49,251-268`). Desktop/headset follows the deeplink; phones get a prompt
  (`ClientApp/src/components/Player.js:272-280,421-437`).
- **2D playback:** always calls `GET /Playback/{id}` with credentials, also for anonymous users, because
  access (public / subscription / entitlement) is decided server-side (`ClientApp/src/components/Player.js:234-244,284-313`).
  200 -> uses `data.url`; 401 -> refresh once and retry; 403 -> gate; anything else -> `/logout`.
  The response also carries `expiresAt` (`API/Controllers/PlaybackController.cs:77`), which the client ignores.
- **HLS:** if the URL contains `.m3u8` and `Hls.isSupported()`, hls.js is used with
  `abrEwmaDefaultEstimate: 600000`; otherwise the URL is assigned to `video.src` (native HLS on iOS/old Safari)
  (`ClientApp/src/components/Player.js:108-155`). The signed token is on the master URL; child playlist and
  segment URIs are rewritten server-side by the media Worker, so no `xhrSetup` is used
  (`ClientApp/src/components/Player.js:127-129`).
- **Signed URL expiry:** not handled. There is no `Hls.Events.ERROR` handler and no re-fetch of `/Playback`
  (the only `hls.on` subscriptions are in the quality selector, `ClientApp/src/components/QualitySelector.js:55-56`).
  Default token TTL server-side is 240 minutes (`MyHub.VideoHosting.Infrastructure/Storage/R2Options.cs:40`).
- **Quality selection:** `QualitySelector` lists `hls.levels` and sets `hls.currentLevel` (-1 = auto)
  (`ClientApp/src/components/QualitySelector.js:39-47,87`); hidden on the native path or with fewer than two
  levels (`ClientApp/src/components/QualitySelector.js:84`).
- **Gates:** with payments enabled, an authenticated refused viewer sees `BuyButton`s for the video and its
  collection plus a subscribe link (`ClientApp/src/components/Player.js:318-330,406-418`).
- **Island player:** anonymous `GET /Playback/{id}` at click time, hls.js with `startLevel: 0`,
  `capLevelToPlayerSize`, 8 s buffer cap (`ClientApp/islands/video-showcase.tsx:35-90`).

---

## 6. Public settings, branding, PaymentMode

`PublicConfigProvider` fetches `GET /Settings/public` once per app load, outside `AuthProvider`
(`ClientApp/src/App.js:15-17`, `ClientApp/src/components/Config/PublicConfigContext.js:22-45`). Failures keep
`DEFAULT_PUBLIC_CONFIG` (`ClientApp/src/components/Config/coolingOff.js:96-105`). The body is normalized by
`normalizePublicConfig` into (`ClientApp/src/components/Config/coolingOff.js:150-176`):

- **Cooling-off / withdrawal:** `coolingOffMode`, `coolingOffDays`, `withdrawalAllowed`, `waiverVersion`;
  consumed through `useCoolingOff()` by `BuyButton`, `SubscribeComponent`, `SuccessComponent`
  (`ClientApp/src/components/Payments/BuyButton.js:29`, `ClientApp/src/components/Stripe/Subscribe/SubscribeComponent.js:29`,
  `ClientApp/src/components/Stripe/Subscribe/SuccessComponent.js:31`).
- **Web analytics:** Umami beacon injected as `<script src="https://{host}/script.js">` when enabled and not
  consent-gated (`ClientApp/src/components/Analytics/WebAnalyticsBeacon.js:34-72,83-102`).
- **Branding:** theme preset, token overrides, layout variants (nav / library / hero / density), logo, favicon,
  hero image, string overrides (`ClientApp/src/components/Config/branding.js:23-47`); applied as CSS custom
  properties on `<body>` by `BrandingProvider` (`ClientApp/src/branding/BrandingProvider.js:50-83`).
  Admin colour/settings sections call `reload()` after saving (`ClientApp/src/components/Admin/sections/BrandingColoursSection.js:38`).
- **PaymentMode:** the API exposes only a boolean `paymentsEnabled`; absent means enabled
  (`ClientApp/src/components/Config/coolingOff.js:107-119`). The **only** consumer is the player: with payments
  off, a refused video shows "create a free account" / "log in" to anonymous users and a plain "not available"
  to signed-in users, and no buy buttons (`ClientApp/src/components/Player.js:58-63,318-319,351-387,404-405`).
  No other screen reads it (repository search for `paymentsEnabled` hits only `Player.js` and `coolingOff.js`):
  `/subscribe`, `BuyButton` outside the player, `MyHubPremiumTile` and the Stripe admin screens are not gated
  by it.

---

## 7. Known bugs (from reading the code)

Each item: location, then a one-line failure scenario. Items needing runtime confirmation are marked
[UNVERIFIED] with the reason.

### Session / auth

1. **Playback and DeoVR never refresh after the access cookie expires.**
   `ClientApp/src/components/Player.js:296-305` relies on a 401, but the API returns 401 only when a `stac`
   cookie is *present* and fails validation (`API/Controllers/PlaybackController.cs:63-65`,
   `API/Controllers/DeoVRController.cs:64-65`). The browser deletes `stac` at the same moment the JWT expires
   (both 1 h: `API/Controllers/AuthController.cs:324,368`, `MyHub.VideoHosting.Services/OAuth/JwtGenerator.cs:30`),
   so the request arrives without the cookie and gets 403.
   Scenario: a subscriber idle for over an hour opens a subscription video and sees the subscribe/buy gate
   instead of the video, although `ltrt` is still valid.
2. **Full reload after one hour logs the user out despite the 8 h refresh token** (server-side cause, client
   depends on it). `ClientApp/src/components/Account/AuthContext.js:67-79` trusts `/auth/isAuthenticated`;
   with no `stac` cookie the API skips the refresh path and deletes `ltrt` (`API/Controllers/AuthController.cs:93,149-155`).
   Scenario: user returns after 70 minutes, presses F5, is shown as logged out, and the refresh cookie is gone.
   **Server half fixed in KAN-151:** `isAuthenticated` no longer deletes `ltrt`. The user is still shown as
   logged out until the client calls the refresh grant on `isAuthenticated:false` (S9).
3. **`ProtectedComponent` redirects to the IdP before auth hydration finishes.**
   `ClientApp/src/components/Routes/ProtectedComponent.js:29-30` calls `login()` during render whenever
   `isAuthenticated` is false, without checking `authResolved` (initially false, `ClientApp/src/components/Account/AuthContext.js:39,45`).
   Scenario: an admin reloads `/editor/{id}`; the app leaves for `/auth/authorize` on first render, a full OAuth
   round trip happens and a new refresh token is issued (which deletes the user's other refresh tokens).
4. **Weak OAuth `state` and PKCE verifier randomness.** `generateRandomString` uses `Math.random()`
   (`ClientApp/src/components/Account/authHelper.js:3-11`), and when a return path is given `state` carries only
   4 random characters (`ClientApp/src/components/Account/AuthContext.js:295-297`).
   Scenario: CSRF protection on the callback rests on about 24 bits from a non-cryptographic PRNG.
5. **PKCE verifier stored in a JS-readable cookie and not removed after use.**
   `ClientApp/src/components/Account/authHelper.js:40-49`, deleted only on the next login
   (`ClientApp/src/components/Account/AuthContext.js:300`), not after exchange (`ClientApp/src/components/Account/AuthContext.js:177`).
   Scenario: any script running on the SPA origin can read verifier and state during the 10-minute window.
6. **No single-flight refresh while refresh tokens rotate.** `refreshTokens` has no in-flight dedupe
   (`ClientApp/src/components/Account/AuthContext.js:242-249`). Since KAN-152 the server rotates per token inside a family
   and treats a second refresh of the same `ltrt` as reuse: it revokes the family (`RefreshTokenService.RotateRefreshToken`).
   Scenario: two requests 401 at once, both refresh with the same `ltrt`, the second gets `400 invalid_grant` and the
   family (including the first request's fresh `ltrt`) is revoked -> `"LoginAgain"` -> `/logout`. Single-flight is now required.
   [UNVERIFIED] no screen was found that fires two refreshing requests concurrently; the race is latent.
7. ~~**Single active session per user**~~ — fixed server-side in KAN-152: each login starts its own refresh-token
   family, so logging in on a phone no longer invalidates the desktop's refresh token.

### Comments (investigated)

Verdict: the reported issue is **refuted for writes and partly confirmed for reads and for the admin view.**

- Writes use the same credential as every other call (the `stac` cookie via `credentials: "include"`), and
  they do go through a 401 -> refresh -> retry path: `fetchWithRefresh` (`ClientApp/src/components/Comments.js:50-61`)
  wraps POST, report and DELETE (`ClientApp/src/components/Comments.js:109,131,159`). The API gates these with
  JwtBearer (`API/Controllers/CommentsController.cs:24`) and JwtBearer reads `stac` (`API/Program.cs:462-467`).
  A missing cookie yields 401, so the refresh works.

8. **Comment list goes stale-anonymous after `stac` expires.** The list read is a plain fetch with no refresh
   (`ClientApp/src/components/Comments.js:66-74`); the API treats a missing/expired token as anonymous and
   returns `isMine=false` (`API/Controllers/CommentsController.cs:61-69`).
   Scenario: after an hour a signed-in user loses the Delete button on their own comments and sees a Report
   flag on them (`ClientApp/src/components/Comments.js:267,278`) until some other call refreshes the cookie.
9. **Admin comment moderation has no refresh path.** `adminApi.request` never retries on 401
   (`ClientApp/src/components/Admin/adminApi.js:6-35`) and backs `getReports`, `dismissReports`,
   `deleteComment`, comment settings (`ClientApp/src/components/Admin/adminApi.js:44,68-79,101-105`).
   Scenario: after an hour in the admin panel every comment action fails with "Request failed (401)". The same
   applies to every other admin section built on `adminApi`.

### Player / upload / editors

10. **Any non-401/403 from `/Playback` logs the user out.** `ClientApp/src/components/Player.js:306-307`.
    Scenario: a video with no completed transcode returns 404 (`API/Controllers/PlaybackController.cs:49-51`)
    and the viewer gets the "session expired" dialog.
11. **Player spins forever on a metadata failure.** `fetchPlayerData` has no try/catch and calls `.json()`
    unconditionally (`ClientApp/src/components/Player.js:200-206`); `setLoading(false)` is never reached.
    Scenario: network error or non-JSON error body on `/blobs/getMetadata` leaves an endless spinner.
12. **No recovery when the signed HLS URL expires.** `ClientApp/src/components/Player.js:126-143` registers no
    error handler and never re-requests `/Playback`. Scenario: a viewer pauses for longer than the token TTL
    (default 240 min, `MyHub.VideoHosting.Infrastructure/Storage/R2Options.cs:40`) and playback fails on resume
    until a manual reload. [UNVERIFIED] the exact failure depends on the media Worker's response to an expired token.
13. **Upload status polling loops forever after the session ends.** On 401 `pollJob` calls `refreshTokens`
    but ignores `"LoginAgain"` and `continue`s (`ClientApp/src/components/FilmUpload.js:276-277`).
    Scenario: refresh token expired during a long transcode; the progress dialog polls every 2.5 s indefinitely.
14. **About editor silently drops saves after the access cookie expires.** `sendEditRequest` has an unused
    `retry` parameter and only logs on failure (`ClientApp/src/components/About/AboutEditorComponent.js:76-93`).
    Scenario: admin edits About for over an hour, clicks save, nothing is saved and no message is shown.
15. **Regulations / Privacy Policy editors log out on validation errors.** 400 triggers a refresh and retry,
    and a second 400 (or any 5xx) navigates to `/logout`
    (`ClientApp/src/components/PrivacyPolicy/PrivacyPolicyEditorComponent.js:90-103`; identical in
    `ClientApp/src/components/Regulations/RegulationsEditorComponent.js:90-103`).
    Scenario: a rejected document shows "session expired" and the edit is lost.
16. **`FilmEditor` logs out on any metadata load failure.** `ClientApp/src/components/FilmEditor.js:64-65`.
    Scenario: opening the editor for a deleted video id shows "session expired".

### Payments

17. **Buy buttons do nothing after the access cookie expires.** `BuyButton.startCheckout` and
    `MyHubPremiumTile.startCheckout` swallow non-OK responses and only re-enable the button
    (`ClientApp/src/components/Payments/BuyButton.js:118-126`, `ClientApp/src/components/Library/MyHubPremiumTile.js:90-98`);
    the checkout controller returns 401 without a valid `stac` (`API/Controllers/StripeCheckoutController.cs:25`).
    Scenario: a signed-in user idle for over an hour clicks Buy and nothing happens.
18. **Subscribe shows a generic error instead of refreshing.** `ClientApp/src/components/Stripe/Subscribe/SubscribeComponent.js:409-418`
    treats 401 like any other failure. Scenario: same idle user clicks Subscribe and sees "unexpected error".

### Minor

19. `setSubscriptionDates` tests `response.code === 201`, a property `Response` does not have; the branch is
    dead (`ClientApp/src/components/Account/AuthContext.js:233`).
20. `checkStripeAccountStatus(role)` passes the role string as the `usingRecurency` flag, so admins start a
    60 s polling loop after login (`ClientApp/src/components/Account/AuthContext.js:164-165,97-102,124`).
21. The hidden "up next" rail still fetches `/blobs/films` on every player mount
    (`ClientApp/src/components/Player.js:23,73-95`).
22. `SignInLandingComponent` imports `isStateValid` from `authHelper`, which does not export it; the local
    definition shadows it (`ClientApp/src/components/Account/SignInLandingComponent.js:3,17`,
    `ClientApp/src/components/Account/authHelper.js:55-61`).

---

## 8. Feature coverage notes (client UI vs API)

- **Catalogue listing / search / sort / filter:** the library loads one page of 24 films with an empty
  `search` parameter and no pagination (`ClientApp/src/components/Library/MyHubLibraryHome.js:47-49`); search
  is a client-side substring filter on those 24 names (`ClientApp/src/components/Library/MyHubLibraryHome.js:62-66`).
  Films beyond the first page are not reachable from the library. No sort or filter UI.
- **Categories / studios / tags:** none. "Category" in the shell refers to CMS page navigation groups
  (`ClientApp/src/components/MyHub/MyHubShell.js:79`), not video categories.
- **Collections ("courses"):** implemented (catalogue, page, admin CRUD, pricing) - see section 3.4.
- **Featured shelf:** implemented (`ClientApp/src/components/Library/useFeaturedShelf.js`).
- **Likes, watchlist, watch progress / resume, related videos:** no UI and no calls. The "up next" rail is a
  disabled placeholder fed by the plain films list (`ClientApp/src/components/Player.js:19-23`).
- **Registration:** the SPA form is `/account/register` (`REACT_APP_ACCOUNT_UI=spa`). An older build had none; every entry point navigated to the API's Identity page
  `/identity/account/register`, removed in KAN-250 (`ClientApp/src/components/Account/Register.js:6`,
  `ClientApp/src/components/Player.js:17`, `ClientApp/src/components/Payments/BuyButton.js:21`).
  Account management likewise links to `/Identity/Account/Manage` (`ClientApp/src/components/MyHub/MyHubShell.js:107`).
- **Display name:** implemented via `/api/profile/display-name` (`ClientApp/src/components/Account/DisplayNameField.js:34,54`).
