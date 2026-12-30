using JetBrains.Annotations;
using SilverModManager.Abstractions.Diagnostics.References;
using SilverModManager.MnemonicDB.Abstractions;
using SilverModManager.Sdk.Loadouts;

namespace SilverModManager.Abstractions.Diagnostics;

/// <summary>
/// Formats a <see cref="LoadoutReference"/> as its loadout name.
/// </summary>
[PublicAPI]
public sealed class LoadoutReferenceFormatter(IConnection conn) : IValueFormatter<LoadoutReference>
{
    /// <inheritdoc />
    public void Format(IDiagnosticWriter writer, ref DiagnosticWriterState state, LoadoutReference value)
    {
        var loadout = Loadout.Load(conn.Db, value.DataId);
        if (loadout.IsValid())
        {
            writer.Write(ref state, loadout.Name);
        }
        else
        {
            writer.Write(ref state, $"Invalid Loadout entity: {value.DataId}".AsSpan());
        }
    }
}
