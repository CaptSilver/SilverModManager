using JetBrains.Annotations;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.Abstractions.Loadouts;
using SilverModManager.MnemonicDB.Abstractions;

namespace SilverModManager.Abstractions.Diagnostics;

/// <summary>
/// Formats a <see cref="LoadoutItemGroupReference"/> as its group name.
/// </summary>
[PublicAPI]
public sealed class LoadoutItemGroupFormatter(IConnection conn) : IValueFormatter<LoadoutItemGroupReference>
{
    /// <inheritdoc />
    public void Format(IDiagnosticWriter writer, ref DiagnosticWriterState state, LoadoutItemGroupReference value)
    {
        var loadoutItemGroup = LoadoutItemGroup.Load(conn.Db, value.DataId);
        if (loadoutItemGroup.IsValid())
        {
            writer.Write(ref state, loadoutItemGroup.AsLoadoutItem().Name);
        }
        else
        {
            writer.Write(ref state, $"Invalid LoadoutItemGroup entity: {value.DataId}".AsSpan());
        }
    }
}
