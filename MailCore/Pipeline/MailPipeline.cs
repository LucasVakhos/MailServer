
public class MailPipeline
{
    public MailEnvelope Run(MailEntity mail)
    {
        return MailAiBrain.Process(mail);
    }
}
