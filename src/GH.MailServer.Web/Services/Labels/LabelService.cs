
namespace GH.MailServer.Web.Services.Labels;

public class LabelService
{
    private readonly Dictionary<string, List<string>> _labels = new();

    public void AddLabel(string messageId, string label)
    {
        if(!_labels.ContainsKey(messageId))
            _labels[messageId] = new List<string>();

        if(!_labels[messageId].Contains(label))
            _labels[messageId].Add(label);
    }

    public void RemoveLabel(string messageId, string label)
    {
        if(_labels.ContainsKey(messageId))
            _labels[messageId].Remove(label);
    }

    public List<string> GetLabels(string messageId)
    {
        return _labels.ContainsKey(messageId) ? _labels[messageId] : new List<string>();
    }
}
