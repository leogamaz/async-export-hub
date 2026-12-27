using ExportHub.Worker.Data;
using ExportHub.Worker.Options;
using ExportHub.Worker.Services;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection(DatabaseOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<WorkerOptions>(builder.Configuration.GetSection(WorkerOptions.SectionName));

builder.Services.AddSingleton<WorkerJobRepository>();
builder.Services.AddHostedService<ExportConsumerService>();

var host = builder.Build();
await host.RunAsync();
