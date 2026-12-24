using Microsoft.AspNetCore.HttpOverrides;
using SmartMetroService.Api.Configurations;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDependencies(builder.Configuration);

// Add Authentication
builder.Services.AddJwtBearerAuthentication(builder.Configuration);

// Add Authorization
builder.Services.AddAuthorization();

// Add services to the container.
builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();

// Configure the HTTP request pipeline.
// A tunnel or proxy ends HTTPS and calls us over HTTP; this restores the client's scheme. By default only a proxy on
// this machine is trusted. Must run first: the HTTPS redirect and the payment callback URLs read the scheme.
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto });

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors("AllowNgFrontend");
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

await app.SeedDatabaseAsync();

app.Run();

public partial class Program { }
