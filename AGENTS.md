# NerdHub Backend

This is the .NET 10 ASP.NET Core API and MongoDB worker. The production app also serves the static SvelteKit build. See [README](README.md) for configuration and the [shared wiki](https://github.com/TheNerdsHub/NerdHub-Docker/wiki) for feature behavior.

## Develop and test

- Run `dotnet test NerdHub-Backend.sln` with the .NET 10 SDK. Use `--filter FullyQualifiedName~ClassName` for focused checks. The endpoint tests use a test host with fake providers and database collections.
- To use the app locally, point `BACKEND_MONGO_URI` at a development database and run `dotnet run --launch-profile http`. The API listens on `http://localhost:5172`. Development exposes `/scalar` and `/openapi/v1.json`. Use `/api/Version/ready` to check database readiness.
- For MongoDB query changes, use the disposable integration suite in the sibling `NerdHub-Docker` checkout. Test both clients when changing response shapes. Check the wire contract fixtures in `Tests` before updating any snapshots.

## Preserve these boundaries

- `Program.cs` registers services and middleware. `Authentication/` defines session, member, admin and bot access. Enforce access server-side and test both login-enabled and open configurations. Keep private member data out of anonymous and bot responses.
- `Controllers/` handles HTTP binding. Keep shared business rules in `Services/`. Keep provider payloads in `Models/Steam/` separate from stored documents and client responses.
- An edition's identity is its MongoDB ObjectId. A Steam App ID is optional. Omit absent values in BSON to preserve the sparse unique index. A group of merged editions still has distinct copies, stores and play modes.
- Preserve cancellation and process-wide Steam pacing when adding outbound calls. Publish catalog changes after successful writes so cached projections and clients see the new revision.
- Keep secrets and machine-specific build settings out of commits. Use fixture accounts and providers when testing jobs that write data or send notifications.
