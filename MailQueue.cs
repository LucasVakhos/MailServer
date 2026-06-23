using System.Collections.Generic;

public class MailQueue
{
    private readonly Queue<MailEntity> _queue = new();

    public void Enqueue(MailEntity mail)
    {
        _queue.Enqueue(mail);
    }

    public bool TryDequeue(out MailEntity mail)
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
