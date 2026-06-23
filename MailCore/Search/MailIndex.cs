
public class MailIndex
{
    private readonly List<MailEntity> _index = new();

    public void Add(MailEntity mail) => _index.Add(mail);

    public List<MailEntity> Search(string q)
    {
        q = q.ToLower();
        return _index.Where(m =>
            (m.Subject + m.Body + m.From).ToLower().Contains(q)
        ).ToList();
    }
}
