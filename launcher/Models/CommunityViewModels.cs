namespace FTBELauncher.Models;

public sealed class CommunicatorUserVm
{
    public string Login { get; init; } = "";
    public string AccountId { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Meta { get; init; } = "";
    public bool Online { get; init; }
    public string Unread { get; init; } = "";
    public bool HasUnread => !string.IsNullOrEmpty(Unread);
}

public sealed class ChatMessageVm
{
    public string Text { get; init; } = "";
    public string Meta { get; init; } = "";
    public bool IsMine { get; init; }
}

public sealed class RoleOptionVm
{
    public string Role { get; init; } = "";
    public string Label { get; init; } = "";
}
