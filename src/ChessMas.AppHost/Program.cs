var builder = DistributedApplication.CreateBuilder(args);

// API keys / connection strings for chat providers are supplied via user-secrets or
// environment variables at run time — never hard-code them here. Example for local dev:
//   dotnet user-secrets set "ChessAgents:claude:ApiKey" "sk-ant-..." --project src/ChessMas.AppHost
// Aspire forwards parameters like this into the referencing project's configuration.
// Both parameters resolve to an empty string when unset rather than being required, so
// `dotnet run` works on a fresh clone with no configuration at all — you can start the
// AppHost and play a human-vs-human game immediately. A side backed by a real model only
// needs the matching value; picking a provider whose credential is blank fails that game,
// not the whole application.
var anthropicApiKey = builder.AddParameter(
    "anthropic-api-key",
    () => builder.Configuration["Parameters:anthropic-api-key"] ?? string.Empty,
    secret: true);

// Foundry auth itself goes through DefaultAzureCredential (az login locally, managed
// identity in production) — no secret to inject for that. The project endpoint is still
// environment-specific, though, so it's a parameter rather than baked into appsettings.json:
//   dotnet user-secrets set "Parameters:foundry-project-endpoint" "https://<resource>.services.ai.azure.com/api/projects/<project>" --project src/ChessMas.AppHost
var foundryProjectEndpoint = builder.AddParameter(
    "foundry-project-endpoint",
    () => builder.Configuration["Parameters:foundry-project-endpoint"] ?? string.Empty);

var orchestrator = builder.AddProject<Projects.ChessMas_Orchestrator>("orchestrator")
    .WithEnvironment("ChessAgents__claude__ApiKey", anthropicApiKey)
    .WithEnvironment("ChessAgents__foundry-gpt4o__ProjectEndpoint", foundryProjectEndpoint)
    .WithEnvironment("ChessAgents__foundry-claude__ProjectEndpoint", foundryProjectEndpoint)
    .WithExternalHttpEndpoints();

builder.AddProject<Projects.ChessMas_Web>("web")
    .WithReference(orchestrator)
    .WaitFor(orchestrator)
    .WithExternalHttpEndpoints();

builder.Build().Run();
