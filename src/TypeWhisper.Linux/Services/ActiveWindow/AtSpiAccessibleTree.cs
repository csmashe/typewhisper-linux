using System.Diagnostics;
using Tmds.DBus.Protocol;

namespace TypeWhisper.Linux.Services.ActiveWindow;

/// <summary>Reads the accessibility tree over a connection of its own, without registering for any event.</summary>
internal sealed class AtSpiAccessibleTree(DBusConnection connection) : IAccessibleTree
{
    private const string CollectionInterface = "org.a11y.atspi.Collection";
    private const int MatchAll = 1;
    private const int MatchAny = 2;
    private const uint SortCanonical = 1;
    internal const int MaxMatches = 8;

    private static readonly MessageValueReader<string> s_readStringVariant =
        static (message, _) => message.GetBodyReader().ReadVariantValue().GetString();

    public static async Task<IAccessibleTree?> ConnectAsync(CancellationToken ct)
    {
        var address = await AtSpiEventClient
            .ResolveA11yBusAddressAsync(static message => Trace.WriteLine($"[FocusedField] {message}"))
            .WaitOrAbandonAsync(ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(address))
        {
            return null;
        }

        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitOrAbandonAsync(ct).ConfigureAwait(false);
            return new AtSpiAccessibleTree(connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        connection.Dispose();
    }

    public Task<List<AtSpiElementRef>> GetAppsAsync(CancellationToken ct)
    {
        return AtSpiEventClient.GetChildrenAsync(
            connection, AtSpiEventClient.RegistryBusName, AtSpiEventClient.RegistryRootPath, ct);
    }

    public async Task<int> GetProcessIdAsync(string busName, CancellationToken ct)
    {
        MessageBuffer message;
        using (var writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: "org.freedesktop.DBus",
                path: "/org/freedesktop/DBus",
                @interface: "org.freedesktop.DBus",
                member: "GetConnectionUnixProcessID",
                signature: "s"
            );
            writer.WriteString(busName);
            message = writer.CreateMessage();
        }

        return (int)await connection.CallMethodAsync(message, AtSpiEventClient.s_readUInt32)
            .WaitOrAbandonAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<string> GetWindowTitleAsync(AtSpiElementRef window, CancellationToken ct)
    {
        MessageBuffer message;
        using (var writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: window.BusName,
                path: window.ObjectPath,
                @interface: AtSpiEventClient.PropertiesInterface,
                member: "Get",
                signature: "ss"
            );
            writer.WriteString(AtSpiEventClient.AccessibleInterface);
            writer.WriteString("Name");
            message = writer.CreateMessage();
        }

        return await connection.CallMethodAsync(message, s_readStringVariant)
            .WaitOrAbandonAsync(ct)
            .ConfigureAwait(false);
    }

    public Task UnlockAsync(AtSpiElementRef app, CancellationToken ct)
    {
        return AtSpiEventClient.PokeAppAsync(connection, app).WaitOrAbandonAsync(ct);
    }

    public Task<List<AtSpiElementRef>> GetChildrenAsync(AtSpiElementRef element, CancellationToken ct)
    {
        return AtSpiEventClient.GetChildrenAsync(connection, element.BusName, element.ObjectPath, ct);
    }

    public Task<uint> GetStatesAsync(AtSpiElementRef element, CancellationToken ct)
    {
        return AtSpiEventClient.GetStateWord0Async(connection, element, ct);
    }

    public Task<uint> GetRoleAsync(AtSpiElementRef element, CancellationToken ct)
    {
        return AtSpiEventClient.GetRoleAsync(connection, element, ct);
    }

    // Same rule as AtSpiUrlExtractor's: at-spi2-atk returns nothing unless empty sets use "match all" and the
    // sort order is canonical.
    public async Task<List<AtSpiElementRef>> FindFocusedAsync(AtSpiElementRef window, CancellationToken ct)
    {
        MessageBuffer message;
        using (var writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(
                destination: window.BusName,
                path: window.ObjectPath,
                @interface: CollectionInterface,
                member: "GetMatches",
                signature: "(aiia{ss}iaiiasib)uib"
            );
            writer.WriteStructureStart();
            writer.WriteArray((int[])[1 << AtSpiEventClient.StateFocusedBit, 0]);
            writer.WriteInt32(MatchAny);
            var attributes = writer.WriteDictionaryStart();
            writer.WriteDictionaryEnd(attributes);
            writer.WriteInt32(MatchAll);
            writer.WriteArray((int[])[]);
            writer.WriteInt32(MatchAll);
            writer.WriteArray((string[])[]);
            writer.WriteInt32(MatchAll);
            writer.WriteBool(false);
            writer.WriteUInt32(SortCanonical);
            writer.WriteInt32(MaxMatches);
            writer.WriteBool(true);
            message = writer.CreateMessage();
        }

        return await connection.CallMethodAsync(message, AtSpiEventClient.s_readElementRefArray)
            .WaitOrAbandonAsync(ct)
            .ConfigureAwait(false);
    }
}
