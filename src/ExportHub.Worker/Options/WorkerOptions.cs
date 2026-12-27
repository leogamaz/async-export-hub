namespace ExportHub.Worker.Options;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";
    public string ConnectionString { get; set; } = string.Empty;
}

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string Username { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
}

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";
    public int BatchSize { get; set; } = 500;
    public int LeaseSeconds { get; set; } = 120;
    public string StorageRootPath { get; set; } = "./exports_data";
}
