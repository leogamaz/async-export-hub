namespace ExportHub.Api.Options;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";
    public string ConnectionString { get; set; } = string.Empty;
    public int SeedOrderCount { get; set; } = 5000;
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

public sealed class ExportStorageOptions
{
    public const string SectionName = "ExportStorage";
    public string RootPath { get; set; } = "./exports_data";
}
