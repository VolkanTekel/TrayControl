using System.Runtime.InteropServices;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TrayControl.Services;

public readonly record struct BluetoothEndpointIdentity(
    string? ContainerId,
    string? BluetoothAddress,
    string? DeviceInstanceId,
    string? EndpointId,
    string? EndpointInstanceId,
    string? FriendlyName);

public readonly record struct BluetoothAudioProperty(Guid Set, uint Id, uint Flags);

public sealed record BluetoothAudioCommandResult(bool HasMatchedEndpoint, int Succeeded, int Attempted, int LastHResult, string Trace);
public sealed record BluetoothAudioEndpointDiagnostic(
    string EndpointId,
    uint State,
    string? FriendlyName,
    string? InterfaceFriendlyName,
    string? ContainerId,
    string? DeviceInstanceId,
    string Matches,
    string TopologyHr,
    string ConnectorHr,
    string ConnectedToHr,
    string PartQueryHr,
    string PartTopologyHr,
    string PartTopologyDeviceIdHr,
    string ConnectorDeviceIdHr,
    string ConnectedDeviceId,
    string GetDeviceHr,
    string PartKsActivateHr,
    string AdapterKsActivateHr);

public static class BluetoothAudioCommands
{
    public static readonly Guid BtAudioPropertySet = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    public const uint PropertyTypeGet = 0x00000001;
    public const uint OneShotReconnect = 0;
    public const uint OneShotDisconnect = 1;

    public static BluetoothAudioProperty Select(bool connect) =>
        new(BtAudioPropertySet, connect ? OneShotReconnect : OneShotDisconnect, PropertyTypeGet);
}

public static class BluetoothEndpointMatcher
{
    private static readonly HashSet<string> GenericInstanceTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "BTHENUM", "BTHLE", "BLUETOOTH", "DEV", "SWD", "MMDEVAPI", "USB", "DISPLAY"
    };

    public static bool IsMatch(BluetoothEndpointIdentity pairedDevice, BluetoothEndpointIdentity endpoint)
    {
        if (TryGuid(pairedDevice.ContainerId, out Guid deviceContainer) &&
            TryGuid(endpoint.ContainerId, out Guid endpointContainer) &&
            deviceContainer == endpointContainer)
            return true;

        string address = NormalizeAddress(pairedDevice.BluetoothAddress ?? string.Empty);
        if (address.Length >= 12)
        {
            string endpointText = string.Join('|', endpoint.EndpointId, endpoint.EndpointInstanceId, endpoint.DeviceInstanceId);
            if (NormalizeAddress(endpointText).Contains(address, StringComparison.Ordinal))
                return true;
        }

        string deviceId = string.Join('|', pairedDevice.DeviceInstanceId, pairedDevice.EndpointId);
        if (deviceId.Length > 0)
        {
            var deviceTokens = GetInstanceTokens(deviceId);
            string endpointIds = string.Join('|', endpoint.EndpointId, endpoint.EndpointInstanceId, endpoint.DeviceInstanceId);
            var endpointTokens = GetInstanceTokens(endpointIds);
            if (deviceTokens.Overlaps(endpointTokens)) return true;
        }

        string pairedName = NormalizeName(pairedDevice.FriendlyName);
        string endpointName = NormalizeName(endpoint.FriendlyName);
        return pairedName.Length >= 6 && string.Equals(pairedName, endpointName, StringComparison.Ordinal);
    }

    private static HashSet<string> GetInstanceTokens(string value) =>
        value.Split(['\\', '/', '#', '&', '{', '}', ':', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 5 && !GenericInstanceTokens.Contains(token))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static string NormalizeAddress(string value) =>
        new(value.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    private static string NormalizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string name = Regex.Replace(value, @"\b(?:hands[\s-]*free(?:\s+ag)?(?:\s+audio)?|ag\s+audio|stereo|a2dp|hfp)\b", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        name = Regex.Replace(name, @"\b(?:headphones?|headsets?|earphones?|speakers?|kulakl[ıi]k(?:lar)?|hoparlor)\b", " ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        name = Regex.Replace(name, @"[()\[\]{}]", " ", RegexOptions.CultureInvariant).Normalize(NormalizationForm.FormD);
        var result = new StringBuilder(name.Length);
        foreach (char character in name)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character)) result.Append(char.ToUpperInvariant(character));
        }
        return result.ToString();
    }

    private static bool TryGuid(string? value, out Guid parsed) =>
        Guid.TryParse(value, out parsed);
}

public sealed class BluetoothAudioEndpointController
{
    private const uint DeviceStateActive = 0x00000001;
    private const uint DeviceStateDisabled = 0x00000002;
    private const uint DeviceStateNotPresent = 0x00000004;
    private const uint DeviceStateUnplugged = 0x00000008;
    private const uint ClsCtxAll = 0x17;
    private const uint StgmRead = 0;
    private const int HResultOk = 0;
    private static readonly Guid DeviceContainerIdKey = new("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C");
    private static readonly Guid DeviceKeyFormat = new("A45C254E-DF1C-4EFD-8020-67D146A850E0");
    private static readonly Guid DeviceFriendlyNameKey = DeviceKeyFormat;
    private static readonly Guid DeviceInstanceIdKey = new("78C34FC8-104A-4ACA-9EA4-524D52996E57");
    private static readonly Guid DeviceInterfaceFriendlyNameKey = new("026E516E-B814-414B-83CD-856D6FEF4822");
    private static readonly Guid DeviceTopologyId = new("2A07407E-6497-4A18-9787-32F79BD0D98F");
    private static readonly Guid PartId = new("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9");
    private static readonly Guid KsControlId = new("28F54685-06FD-11D2-B27A-00A0C9223196");
    private static readonly Guid DeviceEnumeratorClassId = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static bool HasSafePropVariantLayout => IntPtr.Size != 8 || Marshal.SizeOf<PropVariant>() == 24;

    public IReadOnlyList<BluetoothAudioEndpointDiagnostic> DiagnoseEndpoints(IReadOnlyList<BluetoothEndpointIdentity> pairedDevices)
    {
        var result = new List<BluetoothAudioEndpointDiagnostic>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            int enumHr = enumerator.EnumAudioEndpoints(AudioDataFlow.All, 0x0000000F, out collection);
            if (enumHr != HResultOk || collection is null)
            {
                result.Add(new("<EnumAudioEndpoints>", 0, null, null, null, null, string.Empty,
                    FormatHr(enumHr), "-", "-", "-", "-", "-", "-", string.Empty, "-", "-", "-"));
                return result;
            }

            if (collection.GetCount(out uint count) != HResultOk) return result;
            for (uint index = 0; index < count; index++)
            {
                IMMDevice? endpoint = null;
                try
                {
                    if (collection.Item(index, out endpoint) != HResultOk || endpoint is null) continue;
                    endpoint.GetState(out uint state);
                    endpoint.GetId(out string id);
                    BluetoothEndpointIdentity identity = ReadIdentity(endpoint);
                    string? friendly = ReadEndpointProperty(endpoint, new PropertyKey(DeviceFriendlyNameKey, 14), isGuid: false);
                    string? interfaceFriendly = ReadEndpointProperty(endpoint, new PropertyKey(DeviceInterfaceFriendlyNameKey, 2), isGuid: false);
                    string matches = string.Join(", ", pairedDevices
                        .Where(paired => BluetoothEndpointMatcher.IsMatch(paired, identity))
                        .Select(paired => paired.FriendlyName ?? paired.EndpointId ?? "<adsız cihaz>")
                        .Distinct(StringComparer.OrdinalIgnoreCase));
                    TopologyTrace trace = InspectTopology(endpoint, enumerator);
                    result.Add(new BluetoothAudioEndpointDiagnostic(
                        id, state, friendly, interfaceFriendly, identity.ContainerId, identity.DeviceInstanceId, matches,
                        FormatHr(trace.TopologyHr), FormatHr(trace.ConnectorHr), FormatHr(trace.ConnectedToHr),
                        FormatHr(trace.PartQueryHr), FormatHr(trace.PartTopologyHr), FormatHr(trace.PartTopologyDeviceIdHr),
                        FormatHr(trace.ConnectorDeviceIdHr), trace.ConnectedDeviceId ?? string.Empty,
                        FormatHr(trace.GetDeviceHr), FormatHr(trace.PartKsActivateHr), FormatHr(trace.AdapterKsActivateHr)));
                }
                catch { }
                finally { ReleaseCom(endpoint); }
            }
        }
        catch (Exception ex)
        {
            result.Add(new("<CoreAudio>", 0, null, null, null, null, ex.GetType().Name + ": " + ex.Message,
                "-", "-", "-", "-", "-", "-", "-", string.Empty, "-", "-", "-"));
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }
        return result;
    }

    public BluetoothAudioCommandResult Execute(BluetoothEndpointIdentity device, bool connect)
    {
        List<AudioEndpoint> matches = EnumerateMatches(device);
        if (matches.Count == 0) return new(false, 0, 0, HResultOk, "no matching Core Audio endpoint");

        try
        {
            IEnumerable<AudioEndpoint> selected = connect
                ? matches.OrderBy(endpoint => ConnectPriority(endpoint))
                : matches;
            int attempted = 0;
            int succeeded = 0;
            int lastHr = HResultOk;
            var traces = new List<string>();
            foreach (AudioEndpoint endpoint in selected)
            {
                if (connect && succeeded > 0) break;
                attempted++;
                KsPropertyResult result = SendProperty(endpoint.Device, BluetoothAudioCommands.Select(connect));
                lastHr = result.HResult;
                traces.Add($"{endpoint.Identity.FriendlyName ?? endpoint.Identity.EndpointId}: {result.Stage} {FormatHr(result.HResult)}");
                if (result.Succeeded) succeeded++;
            }
            return new(true, succeeded, attempted, lastHr, string.Join(" | ", traces));
        }
        finally
        {
            foreach (AudioEndpoint endpoint in matches) ReleaseCom(endpoint.Device);
        }
    }

    public bool? ReadConnectedState(BluetoothEndpointIdentity device)
    {
        List<AudioEndpoint> matches = EnumerateMatches(device);
        if (matches.Count == 0) return null;
        try
        {
            if (matches.Any(endpoint => endpoint.State == DeviceStateActive)) return true;
            return false;
        }
        finally
        {
            foreach (AudioEndpoint endpoint in matches) ReleaseCom(endpoint.Device);
        }
    }

    private static int ConnectPriority(AudioEndpoint endpoint)
    {
        string name = endpoint.Identity.FriendlyName ?? string.Empty;
        if (name.Contains("hands-free", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("handsfree", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("ag audio", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("headset", StringComparison.OrdinalIgnoreCase))
            return 10;
        if (endpoint.Flow == AudioDataFlow.Render &&
            (name.Contains("stereo", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("a2dp", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("headphones", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("speakers", StringComparison.OrdinalIgnoreCase)))
            return 0;
        return endpoint.Flow == AudioDataFlow.Render ? 1 : 2;
    }

    private static List<AudioEndpoint> EnumerateMatches(BluetoothEndpointIdentity device)
    {
        var matches = new List<AudioEndpoint>();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            foreach (AudioDataFlow flow in new[] { AudioDataFlow.Render, AudioDataFlow.Capture })
            {
                if (enumerator.EnumAudioEndpoints(flow, DeviceStateActive | DeviceStateUnplugged | DeviceStateDisabled | DeviceStateNotPresent, out IMMDeviceCollection collection) != HResultOk)
                    continue;
                try
                {
                    if (collection.GetCount(out uint count) != HResultOk) continue;
                    for (uint index = 0; index < count; index++)
                    {
                        if (collection.Item(index, out IMMDevice endpoint) != HResultOk) continue;
                        bool kept = false;
                        try
                        {
                            endpoint.GetState(out uint state);
                            BluetoothEndpointIdentity identity = ReadIdentity(endpoint);
                            if (BluetoothEndpointMatcher.IsMatch(device, identity))
                            {
                                matches.Add(new AudioEndpoint(endpoint, identity, flow, state));
                                kept = true;
                            }
                        }
                        finally { if (!kept) ReleaseCom(endpoint); }
                    }
                }
                finally { ReleaseCom(collection); }
            }
        }
        catch
        {
            foreach (AudioEndpoint endpoint in matches) ReleaseCom(endpoint.Device);
            matches.Clear();
        }
        finally { ReleaseCom(enumerator); }
        return matches;
    }

    private static TopologyTrace InspectTopology(IMMDevice endpoint, IMMDeviceEnumerator enumerator)
    {
        int failedHr = unchecked((int)0x80004005);
        int topologyHr = failedHr, connectorHr = failedHr, connectedHr = failedHr;
        int partQueryHr = failedHr, partTopologyHr = failedHr, partDeviceIdHr = failedHr;
        int connectorDeviceIdHr = failedHr, getDeviceHr = failedHr, partKsHr = failedHr, adapterKsHr = failedHr;
        string? partDeviceId = null, connectorDeviceId = null;
        object? topologyObject = null, partTopologyObject = null, partKsObject = null, adapterKsObject = null;
        IDeviceTopology? topology = null;
        IConnector? connector = null, connected = null;
        IPart? part = null;
        IMMDevice? adapter = null;

        try
        {
            Guid iidTopology = DeviceTopologyId;
            try { topologyHr = endpoint.Activate(ref iidTopology, ClsCtxAll, IntPtr.Zero, out topologyObject); }
            catch { return MakeTrace(); }
            if (topologyHr != HResultOk || topologyObject is not IDeviceTopology activatedTopology) return MakeTrace();
            topology = activatedTopology;

            try { connectorHr = topology.GetConnector(0, out connector); }
            catch { return MakeTrace(); }
            if (connectorHr != HResultOk || connector is null) return MakeTrace();

            try { connectedHr = connector.GetConnectedTo(out connected); }
            catch { return MakeTrace(); }
            try
            {
                connectorDeviceIdHr = connector.GetDeviceIdConnectedTo(out string id);
                if (connectorDeviceIdHr == HResultOk) connectorDeviceId = id;
            }
            catch { }
            if (connectedHr != HResultOk || connected is null) return MakeTrace();

            part = TryGetPart(connected, out partQueryHr);
            if (part is null) return MakeTrace();

            IntPtr topologyPointer = IntPtr.Zero;
            try
            {
                partTopologyHr = part.GetTopologyObject(out topologyPointer);
                if (partTopologyHr == HResultOk && topologyPointer != IntPtr.Zero)
                {
                    partTopologyObject = Marshal.GetObjectForIUnknown(topologyPointer);
                    if (partTopologyObject is IDeviceTopology connectedTopology)
                    {
                        partDeviceIdHr = connectedTopology.GetDeviceId(out string id);
                        if (partDeviceIdHr == HResultOk) partDeviceId = id;
                    }
                }
            }
            catch { }
            finally { if (topologyPointer != IntPtr.Zero) Marshal.Release(topologyPointer); }

            string? adapterId = !string.IsNullOrWhiteSpace(partDeviceId) ? partDeviceId : connectorDeviceId;
            if (!string.IsNullOrWhiteSpace(adapterId))
            {
                try
                {
                    getDeviceHr = enumerator.GetDevice(adapterId, out adapter);
                    if (getDeviceHr == HResultOk && adapter is not null)
                    {
                        Guid iidKs = KsControlId;
                        adapterKsHr = adapter.Activate(ref iidKs, ClsCtxAll, IntPtr.Zero, out adapterKsObject);
                    }
                }
                catch { }
            }
            try
            {
                Guid iidKs = KsControlId;
                partKsHr = part.Activate(ClsCtxAll, ref iidKs, out partKsObject);
            }
            catch { }
            return MakeTrace();
        }
        catch { return MakeTrace(); }
        finally
        {
            ReleaseCom(adapterKsObject);
            ReleaseCom(partKsObject);
            ReleaseCom(adapter);
            ReleaseCom(partTopologyObject);
            ReleaseCom(part);
            ReleaseCom(connected);
            ReleaseCom(connector);
            ReleaseCom(topology);
            if (topologyObject is not null && !ReferenceEquals(topologyObject, topology)) ReleaseCom(topologyObject);
        }

        TopologyTrace MakeTrace() => new(
            topologyHr, connectorHr, connectedHr, partQueryHr, partTopologyHr, partDeviceIdHr,
            connectorDeviceIdHr, partDeviceId ?? connectorDeviceId, getDeviceHr, partKsHr, adapterKsHr);
    }

    private static IPart? TryGetPart(object connector, out int hr)
    {
        hr = unchecked((int)0x80004005);
        IntPtr unknown = IntPtr.Zero;
        IntPtr partPointer = IntPtr.Zero;
        try
        {
            unknown = Marshal.GetIUnknownForObject(connector);
            Guid iidPart = PartId;
            hr = Marshal.QueryInterface(unknown, in iidPart, out partPointer);
            if (hr != HResultOk || partPointer == IntPtr.Zero) return null;
            return (IPart)Marshal.GetObjectForIUnknown(partPointer);
        }
        catch { return null; }
        finally
        {
            if (partPointer != IntPtr.Zero) Marshal.Release(partPointer);
            if (unknown != IntPtr.Zero) Marshal.Release(unknown);
        }
    }

    private static string FormatHr(int hr) => $"0x{unchecked((uint)hr):X8}";

    private sealed record TopologyTrace(
        int TopologyHr,
        int ConnectorHr,
        int ConnectedToHr,
        int PartQueryHr,
        int PartTopologyHr,
        int PartTopologyDeviceIdHr,
        int ConnectorDeviceIdHr,
        string? ConnectedDeviceId,
        int GetDeviceHr,
        int PartKsActivateHr,
        int AdapterKsActivateHr);

    private static BluetoothEndpointIdentity ReadIdentity(IMMDevice endpoint)
    {
        string? endpointId = null;
        string? containerId = null;
        string? instanceId = null;
        string? connectedDeviceId = null;
        string? interfaceFriendlyName = null;
        string? friendlyName = null;
        try
        {
            try { if (endpoint.GetId(out string id) == HResultOk) endpointId = id; }
            catch { }
            IPropertyStore? store = null;
            try
            {
                if (endpoint.OpenPropertyStore(StgmRead, out store) == HResultOk && store is not null)
                {
                    containerId = ReadProperty(store, new PropertyKey(DeviceContainerIdKey, 2), isGuid: true);
                    instanceId = ReadProperty(store, new PropertyKey(DeviceInstanceIdKey, 256), isGuid: false);
                    interfaceFriendlyName = ReadProperty(store, new PropertyKey(DeviceInterfaceFriendlyNameKey, 2), isGuid: false);
                    friendlyName = ReadProperty(store, new PropertyKey(DeviceFriendlyNameKey, 14), isGuid: false);
                }
            }
            catch { }
            finally { ReleaseCom(store); }
        }
        catch { }
        try { connectedDeviceId = GetConnectedDeviceId(endpoint); }
        catch { }
        return new BluetoothEndpointIdentity(containerId, null, instanceId, endpointId, connectedDeviceId ?? instanceId, interfaceFriendlyName ?? friendlyName);
    }

    private static string? GetConnectedDeviceId(IMMDevice endpoint)
    {
        object? topologyObject = null;
        IDeviceTopology? topology = null;
        IConnector? connector = null;
        IConnector? connected = null;
        try
        {
            Guid iid = DeviceTopologyId;
            if (endpoint.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out topologyObject) != HResultOk ||
                topologyObject is not IDeviceTopology activeTopology)
                return null;
            topology = activeTopology;
            if (topology.GetConnectorCount(out uint count) != HResultOk || count == 0) return null;
            if (topology.GetConnector(0, out connector) != HResultOk || connector is null) return null;
            if (connector.GetConnectedTo(out connected) == HResultOk && connected is not null &&
                connector.GetDeviceIdConnectedTo(out string connectedId) == HResultOk)
                return connectedId;
            return null;
        }
        catch { return null; }
        finally
        {
            ReleaseCom(connected);
            ReleaseCom(connector);
            ReleaseCom(topology);
            if (topologyObject is not null && !ReferenceEquals(topologyObject, topology)) ReleaseCom(topologyObject);
        }
    }

    private static string? ReadProperty(IPropertyStore store, PropertyKey key, bool isGuid)
    {
        try
        {
            if (store.GetValue(ref key, out PropVariant value) != HResultOk) return null;
            try
            {
                if (value.PointerValue == IntPtr.Zero) return null;
                if (isGuid && value.VarType == 72)
                    return Marshal.PtrToStructure<Guid>(value.PointerValue).ToString("D");
                return value.VarType switch
                {
                    8 or 31 => Marshal.PtrToStringUni(value.PointerValue),
                    30 => Marshal.PtrToStringAnsi(value.PointerValue),
                    72 => Marshal.PtrToStructure<Guid>(value.PointerValue).ToString("D"),
                    _ => null
                };
            }
            finally
            {
                try { PropVariantClear(ref value); }
                catch { }
            }
        }
        catch { return null; }
    }

    private static string? ReadEndpointProperty(IMMDevice endpoint, PropertyKey key, bool isGuid)
    {
        IPropertyStore? store = null;
        try
        {
            if (endpoint.OpenPropertyStore(StgmRead, out store) != HResultOk || store is null) return null;
            return ReadProperty(store, key, isGuid);
        }
        catch { return null; }
        finally { ReleaseCom(store); }
    }

    private static KsPropertyResult SendProperty(IMMDevice endpoint, BluetoothAudioProperty command)
    {
        object? topologyObject = null;
        object? partTopologyObject = null;
        object? ksObject = null;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? adapter = null;
        IDeviceTopology? topology = null;
        IDeviceTopology? connectedTopology = null;
        IConnector? connector = null;
        IConnector? connected = null;
        IPart? part = null;
        string stage = "IMMDevice.Activate(IDeviceTopology)";
        int hr = unchecked((int)0x80004005);
        try
        {
            Guid iid = DeviceTopologyId;
            hr = endpoint.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out topologyObject);
            if (hr != HResultOk || topologyObject is not IDeviceTopology activatedTopology)
                return new KsPropertyResult(false, hr, stage);
            topology = activatedTopology;

            stage = "IDeviceTopology.GetConnector(0)";
            hr = topology.GetConnector(0, out connector);
            if (hr != HResultOk || connector is null) return new KsPropertyResult(false, hr, stage);

            stage = "IConnector.GetConnectedTo";
            hr = connector.GetConnectedTo(out connected);
            if (hr != HResultOk || connected is null) return new KsPropertyResult(false, hr, stage);

            stage = "QI(IConnector -> IPart)";
            part = TryGetPart(connected, out hr);
            if (part is null) return new KsPropertyResult(false, hr, stage);

            stage = "IPart.GetTopologyObject";
            IntPtr connectedTopologyPointer = IntPtr.Zero;
            try
            {
                hr = part.GetTopologyObject(out connectedTopologyPointer);
                if (hr != HResultOk || connectedTopologyPointer == IntPtr.Zero)
                    return new KsPropertyResult(false, hr, stage);
                partTopologyObject = Marshal.GetObjectForIUnknown(connectedTopologyPointer);
            }
            finally { if (connectedTopologyPointer != IntPtr.Zero) Marshal.Release(connectedTopologyPointer); }

            if (partTopologyObject is not IDeviceTopology activeConnectedTopology)
                return new KsPropertyResult(false, unchecked((int)0x80004002), "IPart topology cast");
            connectedTopology = activeConnectedTopology;
            stage = "connected IDeviceTopology.GetDeviceId";
            hr = connectedTopology.GetDeviceId(out string connectedDeviceId);
            if (hr != HResultOk || string.IsNullOrWhiteSpace(connectedDeviceId))
            {
                stage = "IConnector.GetDeviceIdConnectedTo";
                hr = connector.GetDeviceIdConnectedTo(out connectedDeviceId);
            }
            if (hr != HResultOk || string.IsNullOrWhiteSpace(connectedDeviceId))
                return new KsPropertyResult(false, hr, stage);

            stage = "IMMDeviceEnumerator.GetDevice(connected topology id)";
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            hr = enumerator.GetDevice(connectedDeviceId, out adapter);
            if (hr != HResultOk || adapter is null) return new KsPropertyResult(false, hr, stage);

            stage = "connected IMMDevice.Activate(IKsControl)";
            Guid iidKs = KsControlId;
            hr = adapter.Activate(ref iidKs, ClsCtxAll, IntPtr.Zero, out ksObject);
            if (hr != HResultOk || ksObject is not IKsControl ksControl)
                return new KsPropertyResult(false, hr, stage);

            stage = $"IKsControl.KsProperty(id={command.Id},flags=GET)";
            var property = new KsPropertyHeader { Set = command.Set, Id = command.Id, Flags = command.Flags };
            hr = ksControl.KsProperty(ref property, (uint)Marshal.SizeOf<KsPropertyHeader>(), IntPtr.Zero, 0, out _);
            return new KsPropertyResult(hr == HResultOk, hr, stage);
        }
        catch (Exception ex) { return new KsPropertyResult(false, hr, $"{stage} ({ex.GetType().Name})"); }
        finally
        {
            ReleaseCom(ksObject);
            ReleaseCom(adapter);
            ReleaseCom(enumerator);
            ReleaseCom(part);
            ReleaseCom(connected);
            ReleaseCom(connector);
            ReleaseCom(partTopologyObject);
            if (topology is not null) ReleaseCom(topology);
            if (topologyObject is not null && !ReferenceEquals(topologyObject, topology)) ReleaseCom(topologyObject);
        }
    }

    private sealed record KsPropertyResult(bool Succeeded, int HResult, string Stage);

    private static void ReleaseCom(object? value)
    {
        try
        {
            if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }
        catch { }
    }

    private sealed record AudioEndpoint(IMMDevice Device, BluetoothEndpointIdentity Identity, AudioDataFlow Flow, uint State);

    private enum AudioDataFlow { Render = 0, Capture = 1, All = 2 }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(AudioDataFlow flow, uint stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(AudioDataFlow flow, int role, out IMMDevice endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int OpenPropertyStore(uint access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector connector);
        [PreserveSig] int GetSubunitCount(out uint count);
        [PreserveSig] int GetSubunit(uint index, out IntPtr subunit);
        [PreserveSig] int GetPartById(uint id, out IntPtr part);
        [PreserveSig] int GetDeviceId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSignalPath(IntPtr from, IntPtr to, [MarshalAs(UnmanagedType.Bool)] bool rejectMixedPaths, out IntPtr parts);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IConnector
    {
        [PreserveSig] int GetType(out int type);
        [PreserveSig] int GetDataFlow(out AudioDataFlow flow);
        [PreserveSig] int ConnectTo(IConnector other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        [PreserveSig] int GetConnectedTo(out IConnector connector);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("AE2DE0E4-5BCA-4F2D-AA46-5D13F8FDB3A9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPart
    {
        [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetLocalId(out uint id);
        [PreserveSig] int GetGlobalId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetPartType(out int type);
        [PreserveSig] int GetSubType(out Guid subtype);
        [PreserveSig] int GetControlInterfaceCount(out uint count);
        [PreserveSig] int GetControlInterface(uint index, out IntPtr controlInterface);
        [PreserveSig] int EnumPartsIncoming(out IntPtr parts);
        [PreserveSig] int EnumPartsOutgoing(out IntPtr parts);
        [PreserveSig] int GetTopologyObject(out IntPtr topology);
        [PreserveSig] int Activate(uint clsCtx, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        [PreserveSig] int RegisterControlChangeCallback(ref Guid iid, IntPtr notify);
        [PreserveSig] int UnregisterControlChangeCallback(IntPtr notify);
    }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KsPropertyHeader property, uint propertyLength, IntPtr data, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsMethod(IntPtr method, uint methodLength, IntPtr data, uint dataLength, out uint bytesReturned);
        [PreserveSig] int KsEvent(IntPtr eventData, uint eventLength, IntPtr data, uint dataLength, out uint bytesReturned);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(Guid formatId, uint propertyId) { FormatId = formatId; PropertyId = propertyId; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public IntPtr PointerValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KsPropertyHeader
    {
        public Guid Set;
        public uint Id;
        public uint Flags;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);
}
