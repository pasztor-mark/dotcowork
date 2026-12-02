namespace Dwa.Protocol.Fold;

public readonly record struct SessionRef(string Sender, string Sid)
{
    public string Person
    {
        get
        {
            var i = Sender.IndexOf('/');
            return i < 0 ? Sender : Sender[..i];
        }
    }
}
