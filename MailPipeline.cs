public class MailPipeline
{
    private readonly IMailStore _store;

    public MailPipeline(IMailStore store)
    {
        _store = store;
    }

    public async Task<MailEnvelope> ProcessAsync(MailEntity mail)
    {
        var insight = MailAiPipeline.Analyze(mail);
        var decision = MailAiAgent.Think(mail);

        mail.ThreadKey = SmartThreadEngine.Key(mail.From, mail.Subject);
        mail.PriorityScore = PriorityEngine.Score(mail.Subject, mail.From);

        await _store.SaveMailAsync(mail);

        return new MailEnvelope
        {
            Mail = mail,
            Insight = insight,
            Decision = decision
        };
    }
}
