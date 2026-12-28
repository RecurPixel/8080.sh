namespace Eighty80.Domain.Enums;

public enum OutboxStatus
{
    Queued,
    Processing,
    Done,
    Dlq
}
