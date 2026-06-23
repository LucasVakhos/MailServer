using System.Collections.Generic;
using System.Linq;

public static class MailSearchEngine
{
    public static List<MailEntity> Search(List<MailEntity> mails, string query)
    {
        var q = query.ToLower();

        return mails.Where(m =>
            (m.Subject + m.Body + m.From).ToLower().Contains(q)
        ).ToList();
    }
}
