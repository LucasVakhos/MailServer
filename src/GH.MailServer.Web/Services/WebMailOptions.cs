namespace GH.MailServer.Web.Services;

public sealed class WebMailOptions
{
    public string StorePath { get; set; } = "mailstore";
    public string QueuePath { get; set; } = "queue";
    public string UsersPath { get; set; } = "users.json";
    public string CampaignsPath { get; set; } = "campaigns";
    public string DefaultDomain { get; set; } = "local.test";
    public List<string> LocalDomains { get; set; } = ["local.test", "localhost"];
    public bool OutboundEnabled { get; set; } = true;
    public int OutboundParallelism { get; set; } = 2;
    public int OutboundMessagesPerMinute { get; set; } = 30;
    public int MaxDeliveryAttempts { get; set; } = 5;
    public string HeloName { get; set; } = "mail.local.test";
    public string? RelayHost { get; set; }
    public int RelayPort { get; set; } = 25;
    public string? RelayUser { get; set; }
    public string? RelayPassword { get; set; }
    public bool UseStartTls { get; set; }

    public string SpamPath { get; set; } = "spam";
    public int SpamThreshold { get; set; } = 60;
    public bool ClusterEnabled { get; set; } = false;
    public string NodeName { get; set; } = "node-1";
    public int QueueShardCount { get; set; } = 1;
    public string ClusterMetricsPath { get; set; } = "../GH.MailServer.Smtp/cluster-metrics.json";
}
