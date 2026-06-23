using System.Text.Json;
using Microsoft.Extensions.Options;

namespace GH.MailServer.Web.Services;

public sealed class RulesEngineService(IOptions<WebMailOptions> options, MailStoreWebService mail)
{
    private readonly WebMailOptions _options = options.Value;
    private readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    public IReadOnlyList<MailRule> List(string ownerEmail) => Load(ownerEmail).OrderBy(x => x.Order).ToList();

    public void Save(string ownerEmail, RuleEditModel model)
    {
        var rules = Load(ownerEmail).ToList();
        var id = string.IsNullOrWhiteSpace(model.Id) ? Guid.NewGuid().ToString("N") : model.Id;
        var rule = new MailRule(
            id,
            model.Name.Trim(),
            model.Enabled,
            model.Order,
            model.Field,
            model.Operator,
            model.Value.Trim(),
            model.Action,
            model.Target.Trim(),
            DateTime.UtcNow);

        var index = rules.FindIndex(x => x.Id == id);
        if (index >= 0) rules[index] = rule;
        else rules.Add(rule);
        SaveAll(ownerEmail, rules);
    }

    public void Delete(string ownerEmail, string id)
    {
        var rules = Load(ownerEmail).Where(x => x.Id != id).ToList();
        SaveAll(ownerEmail, rules);
    }

    public RulesApplyResult ApplyInbox(string ownerEmail)
    {
        var rules = Load(ownerEmail).Where(x => x.Enabled).OrderBy(x => x.Order).ToList();
        if (rules.Count == 0) return new RulesApplyResult(0, 0);

        var moved = 0;
        var checkedCount = 0;
        foreach (var row in mail.List(ownerEmail, "Inbox").ToList())
        {
            checkedCount++;
            var message = mail.Read(ownerEmail, "Inbox", row.FileName);
            if (message is null) continue;

            foreach (var rule in rules)
            {
                if (!IsMatch(rule, row, message)) continue;

                switch (rule.Action)
                {
                    case RuleAction.MoveTo:
                        mail.Move(ownerEmail, "Inbox", row.FileName, string.IsNullOrWhiteSpace(rule.Target) ? "Archive" : rule.Target);
                        moved++;
                        break;
                    case RuleAction.Delete:
                        mail.Delete(ownerEmail, "Inbox", row.FileName);
                        moved++;
                        break;
                    case RuleAction.MarkSpam:
                        mail.Move(ownerEmail, "Inbox", row.FileName, "Spam");
                        moved++;
                        break;
                }

                break;
            }
        }

        return new RulesApplyResult(checkedCount, moved);
    }

    private static bool IsMatch(MailRule rule, MailRow row, MailMessageView message)
    {
        var source = rule.Field switch
        {
            RuleField.From => row.From,
            RuleField.To => row.To,
            RuleField.Subject => row.Subject,
            RuleField.Body => message.Body,
            RuleField.Any => row.From + "\n" + row.To + "\n" + row.Subject + "\n" + message.Body,
            _ => ""
        };

        var value = rule.Value ?? "";
        return rule.Operator switch
        {
            RuleOperator.Contains => source.Contains(value, StringComparison.OrdinalIgnoreCase),
            RuleOperator.Equals => source.Equals(value, StringComparison.OrdinalIgnoreCase),
            RuleOperator.StartsWith => source.StartsWith(value, StringComparison.OrdinalIgnoreCase),
            RuleOperator.EndsWith => source.EndsWith(value, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private IReadOnlyList<MailRule> Load(string ownerEmail)
    {
        var path = GetPath(ownerEmail);
        if (!File.Exists(path)) return DefaultRules();
        try
        {
            return JsonSerializer.Deserialize<List<MailRule>>(File.ReadAllText(path), _json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveAll(string ownerEmail, IReadOnlyList<MailRule> rules)
    {
        var path = GetPath(ownerEmail);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(rules, _json));
    }

    private string GetPath(string ownerEmail) => Path.Combine(Path.GetFullPath(_options.StorePath), SafeName(ownerEmail), "rules.json");
    private static string SafeName(string value) => new string(value.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Replace('@', '_');

    private static IReadOnlyList<MailRule> DefaultRules() =>
    [
        new MailRule(Guid.NewGuid().ToString("N"), "Promo в Promotions", false, 10, RuleField.Subject, RuleOperator.Contains, "promo", RuleAction.MoveTo, "Promotions", DateTime.UtcNow),
        new MailRule(Guid.NewGuid().ToString("N"), "Invoice в Billing", false, 20, RuleField.Subject, RuleOperator.Contains, "invoice", RuleAction.MoveTo, "Billing", DateTime.UtcNow)
    ];
}

public sealed record MailRule(string Id, string Name, bool Enabled, int Order, RuleField Field, RuleOperator Operator, string Value, RuleAction Action, string Target, DateTime UpdatedUtc);
public sealed record RulesApplyResult(int Checked, int Changed);

public sealed class RuleEditModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Order { get; set; } = 100;
    public RuleField Field { get; set; } = RuleField.From;
    public RuleOperator Operator { get; set; } = RuleOperator.Contains;
    public string Value { get; set; } = "";
    public RuleAction Action { get; set; } = RuleAction.MoveTo;
    public string Target { get; set; } = "Archive";
}

public enum RuleField { From, To, Subject, Body, Any }
public enum RuleOperator { Contains, Equals, StartsWith, EndsWith }
public enum RuleAction { MoveTo, Delete, MarkSpam }

// Extended conditions: SpamScore, SpfFail, DkimFail, DmarcFail, Reputation
