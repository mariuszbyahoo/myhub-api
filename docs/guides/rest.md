# REST reference

The HTTP/REST endpoint reference is generated from the API's OpenAPI document and rendered with
**Redoc** as a self-contained page.

👉 **[Open the REST API reference](../rest/index.html)** (also in the top navigation as **REST (OpenAPI)**).

## How it's produced

The API uses **Swashbuckle** (already wired: `AddSwaggerGen` + Development-gated `UseSwagger`). Its
document is **OpenAPI 3.0.1**. DocFX's native REST support only understands Swagger 2.0, so instead of
DocFX rendering it, we render the 3.0.1 spec with Redoc and embed the result under `docs/_site/rest/`
(the same static-embed pattern planned for the TypeDoc frontend reference).

### Regenerate locally

The spec + rendered page are **git-ignored** (regenerated on demand). Two steps:

```bash
# 1) Emit the OpenAPI spec -> docs/rest/openapi.json
#    Swashbuckle's build-time doc tools are incompatible with this app (Swashbuckle 6.5.0 + net10),
#    so emit it from a short local run of the API (Development, with a database available):
ASPNETCORE_ENVIRONMENT=Development dotnet run --project MyHub.VideoHosting.API
#    then, from another shell, save the doc (port per the run's "Now listening on" line):
curl -s http://127.0.0.1:5201/swagger/v1/swagger.json -o docs/rest/openapi.json
#    (stop the API afterwards)

# 2) Render it to a self-contained Redoc page -> docs/rest/index.html
npx @redocly/cli build-docs docs/rest/openapi.json -o docs/rest/index.html
```

Then `dotnet docfx build docs/docfx.json` copies `docs/rest/**` into `docs/_site/rest/`, and the
**REST (OpenAPI)** top-nav entry links to it.

> Later: an OpenAPI emit path of `docs/rest/openapi.json` is the seam a future phase can wire into a
> build-time generator if the API's OpenAPI stack is modernized (e.g. the built-in `AddOpenApi`).
