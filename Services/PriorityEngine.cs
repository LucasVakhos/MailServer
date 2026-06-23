
public static class PriorityEngine
{
    public static int Score(string subject, string from)
    {
        int score = 0;
        if (subject.ToLower().Contains("urgent")) score += 50;
        if (from.Contains("boss")) score += 70;
        return score;
    }
}
