var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// "orchestrator" resolves via Aspire service discovery — see AppHost's
// WithReference(orchestrator) wiring on this project.
builder.Services.AddHttpClient("Orchestrator", client =>
{
    client.BaseAddress = new Uri("https://orchestrator");
});

var app = builder.Build();
app.MapDefaultEndpoints();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStaticFiles();
app.UseAntiforgery();

app.MapRazorComponents<ChessMas.Web.Components.App>()
    .AddInteractiveServerRenderMode();

app.Run();
