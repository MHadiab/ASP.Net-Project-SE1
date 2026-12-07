namespace Ledger_and_Inventory_Service.Events;

public class OutboxOptions
{
    public bool Enabled { get; set; }
    public string RabbitMqUrl { get; set; } = "";
    public int PollIntervalMs { get; set; } = 500;
    public int PublishTimeoutMs { get; set; } = 5000;
}
