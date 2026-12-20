using LedgerDashboard.Components;
using LedgerDashboard.Services;
using System.Net.Http.Headers;

var builder = WebApplication.CreateBuilder(args);
if (!builder.Environment.IsDevelopment())
    throw new InvalidOperationException("The operator dashboard requires operator authentication before it can run outside Development.");
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddHttpClient<LedgerClient>(client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Ledger:BaseUrl"] ?? "http://localhost:8082");
    client.Timeout = TimeSpan.FromSeconds(15);
    var token = builder.Configuration["Ledger:ServiceToken"];
    if (!string.IsNullOrWhiteSpace(token))
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
});
var app = builder.Build();
app.UseStaticFiles();
app.UseAntiforgery();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
