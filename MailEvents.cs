using System;

public static class MailEvents
{
    public static event Action<MailEntity> OnMailReceived;
    public static event Action<MailEntity> OnMailProcessed;

    public static void RaiseReceived(MailEntity mail)
        => OnMailReceived?.Invoke(mail);

    public static void RaiseProcessed(MailEntity mail)
        => OnMailProcessed?.Invoke(mail);
}
