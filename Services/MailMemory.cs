
using System.Collections.Generic;

public static class MailMemory
{
    public static List<string> Memory = new();

    public static void Store(string text)
    {
        Memory.Add(text.ToLower());
    }
}
