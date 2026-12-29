# MyHub Documentation

Local developer documentation for the MyHub video-hosting backend.

> **Local-only.** This site is built and read on your machine (`dotnet docfx`). It is source in git but is **not hosted, deployed, or published** anywhere.

## Start here

**[Architecture map](ARCHITECTURE.md)** — a 10-minute orientation to the whole codebase: project
layout, the four request paths that matter, the data-model rules, the deploy topology, and the
invariants and traps this codebase punishes you for not knowing. Read it before your first change.

## Sections

| Section | Status | What it covers |
| --- | --- | --- |
| [Architecture](ARCHITECTURE.md) | ✅ written | Orientation map + invariants and traps |
| [Guides](guides/getting-started.md) | ✅ shell | Getting started + how to build/serve these docs |
| [API (C#)](api/) | ✅ generated | C# API reference, generated from XML doc comments across the solution's library projects |
| [Frontend (TypeDoc)](guides/frontend.md) | 🚧 placeholder | React/TypeScript reference (a later phase) |
| [REST (OpenAPI)](guides/rest.md) | 🚧 placeholder | HTTP endpoint reference from the API's OpenAPI document (a later phase) |

## Build & view locally

```bash
# from the repo root (MyHub.VideoHosting/)
dotnet docfx metadata docs/docfx.json   # generate the C# API YAML into docs/api
dotnet docfx build    docs/docfx.json   # build the static site into docs/_site
dotnet docfx serve    docs/_site        # serve at http://localhost:8080
```

The `docs/api/` (generated metadata) and `docs/_site/` (built site) folders are git-ignored — only the documentation **source** is committed.
