
public static class SmartThreadEngine
{
    public static string Key(string from, string subject)
    {
        return from + ":" + subject.Replace("Re:", "").Trim().ToLower();
    }
}
