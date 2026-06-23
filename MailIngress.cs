public class MailIngress
{
    private readonly MailQueue _queue;

    public MailIngress(MailQueue queue)
    {
        _queue = queue;
    }

    public void Receive(MailEntity mail)
    {
        _queue.Enqueue(mail);
    }
}
