using MemoryPack;

namespace SilverModManager.ProxyConsole.Messages;

[MemoryPackable]
public partial class ProgramArgumentsResponse : IMessage
{
    public required string[] Arguments { get; init; }

    /// <summary>
    /// The main process's access token. The server runs nothing for a response without the right one. Null from a client
    /// that has none to give.
    /// </summary>
    public string? Token { get; init; }

}
