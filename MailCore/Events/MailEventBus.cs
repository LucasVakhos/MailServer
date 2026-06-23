
using System.Collections.Generic;

public static class MailEventBus
{
    private static readonly Queue<MailEntity> _queue = new();

    public static void Publish(MailEntity mail) => _queue.Enqueue(mail);

    public static bool TryConsume(out MailEntity mail)
    {
        if (_queue.Count == 0)
        {
            mail = null;
            return false;
        }

        mail = _queue.Dequeue();
        return true;
    }
}
