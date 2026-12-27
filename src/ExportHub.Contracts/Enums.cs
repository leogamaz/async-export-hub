namespace ExportHub.Contracts;

public enum ExportFormat
{
    Csv,
    Xlsx
}

public enum ExportJobStatus
{
    Pending,
    Processing,
    Completed,
    Failed,
    Cancelled
}

public enum OrderStatus
{
    Pending,
    Paid,
    Shipped,
    Delivered,
    Cancelled
}

public enum OrderRegion
{
    North,
    South,
    East,
    West
}
