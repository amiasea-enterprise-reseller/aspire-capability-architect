namespace Amiasea.Aspire.Workflow;

public sealed class ServiceBusQueueOptions
{
    public string Name { get; set; } = "";
    public int MaxDeliveryCount { get; set; }
    public TimeSpan LockDuration { get; set; }
}
