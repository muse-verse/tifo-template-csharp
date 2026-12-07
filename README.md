<!-- SPDX-License-Identifier: MIT-0 -->

# Tifo C# service template

A small ASP.NET Core 10 LTS HTTP service with strict Roslyn analysis, Central Package Management, and the shared Tifo runtime, CI, and container contract. The starter runs without external services. The template is private, so your GitHub credentials need access to it and permission to create the destination repository.

## Start a service

```sh
tifo init --owner YOUR_ORG --name orders-api --template csharp --dir ./orders-api
cd orders-api
make setup
make run
```

Use the .NET 10 LTS SDK version pinned in `global.json` (`10.0.404`). The Make targets use GNU Make and standard Unix tools on Linux, macOS, or WSL2. On other platforms run the same `dotnet` commands, starting with `dotnet restore Service.slnx --locked-mode`, `dotnet build Service.slnx -c Release --no-restore`, and `dotnet run --project src/Service/Service.csproj -c Release --no-build`. Docker and network access are required for image builds and security scans. For an existing .NET application, run Tifo from its clone with `--on-existing adopt`.

The starter uses Central Package Management (`Directory.Packages.props`), package source mapping (`nuget.config`), NuGet audit (`NuGetAuditLevel=high`, `NuGetAuditMode=all`), and `packages.lock.json` lockfiles. `dotnet restore --locked-mode` rejects lockfile drift. The runtime application (`src/Service`) adds zero external NuGet dependencies beyond the ASP.NET Core 10 framework.

## Runtime contract

`GET /healthz` returns `200` and `ok\n`. `GET /readyz` returns the same response while accepting traffic, and `503` with `not ready\n` before startup completes or once shutdown begins. Both responses are plain text and disable caching. On SIGTERM the application withdraws readiness, rejects new non-probe requests with `503`, and drains active requests within `SHUTDOWN_TIMEOUT`.

See [the environment example](.env.example) for configuration. `PORT` defaults to 8080 and Kestrel binds to all interfaces without a `Server` header. Duration values are positive integers with an `ms`, `s`, or `m` suffix. Header, keep-alive, body size, and request deadline limits bound incoming traffic. Handlers that call downstream services should pass `HttpContext.RequestAborted`. The service validates configuration before listening and names invalid settings without exposing their values.

The default JSON logs go to stdout with service name, version, request ID, route pattern, status, and duration. The logger omits raw URLs, query strings, authorization headers, and request bodies. Extend the app in `src/Service/ServiceApp.cs` and validate data entering new endpoints. Keep deployment and organization policy in Tifo or in your deployment environment.

## Checks and releases

`make help` lists the developer commands. `make check` runs `dotnet format --verify-no-changes`, Release compilation with `TreatWarningsAsErrors`, xUnit tests, and Cobertura coverage. `make test-concurrency` covers concurrent requests and graceful shutdown.

Use `make docker-build docker-test` to test the non-root chiseled container (`10001:10001`) with a read-only root filesystem. The chiseled runtime contains only the .NET 10 ASP.NET Core runtime and the published service without a shell or package manager. Run `make security` to audit NuGet packages, workflows, source, and the built image. Dependabot opens reviewed updates for NuGet, Actions, and base image pins. Update `global.json` and the Docker digests together.

In a generated repository, a `vMAJOR.MINOR.PATCH` tag on a commit reachable from the default branch triggers a release. It scans the OCI image before publishing the same artifact to GHCR. The release includes version and commit tags, SBOM, provenance, and the image digest. Publishing uses that repository's Actions token. The starter repository itself does not publish images.
