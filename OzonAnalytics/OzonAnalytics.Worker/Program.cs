using OzonAnalytics.Infrastructure;
using OzonAnalytics.Worker;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOptions(builder.Configuration);
builder.Services.AddDatabase(builder.Configuration);
builder.Services.AddRedis(builder.Configuration);
builder.Services.AddRepositories();
builder.Services.AddCore(builder.Configuration);
builder.Services.AddProtectionData();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
