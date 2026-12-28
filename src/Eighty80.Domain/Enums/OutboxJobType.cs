namespace Eighty80.Domain.Enums;

public enum OutboxJobType
{
    ScoreEvent,
    DeliverNotification,
    BurstDigest,
    PaddleSync
}
