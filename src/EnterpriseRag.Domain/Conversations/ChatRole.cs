namespace EnterpriseRag.Domain.Conversations;

/// <summary>Who wrote a message. Stored as its name; the order of the values (User first) is the order within one turn.</summary>
public enum ChatRole
{
    User = 0,
    Assistant = 1,
}
