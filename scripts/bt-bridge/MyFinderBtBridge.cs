// .NET Framework 4.8, C# 5. Resolve WinRT metadata at runtime (no SDK reference).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;

internal static class MyFinderBtBridge
{
    const int ConnectionMs = 4000, GattMs = 4500;
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    [DataContract]
    sealed class Root
    {
        [DataMember] public string mac;
        [DataMember] public bool le { get; set; }
        [DataMember] public bool hasBat { get; set; }
    }

    [DataContract]
    sealed class Request
    {
        [DataMember(IsRequired = true)] public Root[] roots;
        [DataMember] public bool? allowGatt;
    }

    [DataContract]
    sealed class Row
    {
        [DataMember] public string addr;
        [DataMember] public bool le;
        [DataMember] public bool? conn;
        [DataMember] public string err;
        [DataMember] public int? cls;
        [DataMember] public int? gatt;
    }

    [DataContract]
    sealed class Response
    {
        [DataMember] public List<Row> aep = new List<Row>();
        [DataMember] public string aep_error;
    }

    static T Decode<T>(string json)
    {
        using (var input = new MemoryStream(Utf8.GetBytes(json)))
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(input);
    }

    static string Encode(Response response)
    {
        using (var output = new MemoryStream())
        {
            new DataContractJsonSerializer(typeof(Response)).WriteObject(output, response);
            return Utf8.GetString(output.ToArray());
        }
    }

    static Request Parse(string json, bool once)
    {
        if (String.IsNullOrWhiteSpace(json) && once) json = "[]";
        Request request = once && json.TrimStart().StartsWith("[", StringComparison.Ordinal)
            ? new Request { roots = Decode<Root[]>(json) } : Decode<Request>(json);
        if (request == null || request.roots == null) throw new FormatException();
        foreach (Root root in request.roots)
        {
            if (root == null || root.mac == null) throw new FormatException();
            string mac = root.mac.Replace(":", "").Replace("-", "");
            ulong address;
            if (mac.Length != 12 || !UInt64.TryParse(mac, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out address)) throw new FormatException();
            root.mac = address.ToString("X12", CultureInfo.InvariantCulture);
        }
        if (!request.allowGatt.HasValue) request.allowGatt = once;
        return request;
    }

    static int Remaining(long elapsed, int budget, int cap)
    {
        return (int)Math.Max(0L, Math.Min(cap, budget - elapsed));
    }

    static void Release(object value)
    {
        var handle = value as IDisposable;
        if (handle == null) return;
        try { handle.Dispose(); }
        catch (Exception) { /* An unplugged device must not prevent closing other handles. */ }
    }

    // Keep initialization lazy. Empty requests and --self-test never touch WinRT.
    static class WinRT
    {
        const string Profile = "GenericAttributeProfile.";
        static Type Bluetooth(string name)
        {
            return Type.GetType("Windows.Devices.Bluetooth." + name +
                ", Windows.Devices.Bluetooth, ContentType=WindowsRuntime", true);
        }

        static MethodInfo FindAsTask()
        {
            foreach (MethodInfo method in typeof(WindowsRuntimeSystemExtensions).GetMethods())
            {
                ParameterInfo[] args = method.GetParameters();
                if (method.Name == "AsTask" && args.Length == 1 &&
                    args[0].ParameterType.Name == "IAsyncOperation`1") return method;
            }
            throw new MissingMethodException();
        }

        static readonly MethodInfo AsTask = FindAsTask();
        static readonly MethodInfo Cancel = Type.GetType(
            "Windows.Foundation.IAsyncInfo, Windows.Foundation, ContentType=WindowsRuntime", true).GetMethod("Cancel");
        static readonly Type Classic = Bluetooth("BluetoothDevice");
        static readonly Type LE = Bluetooth("BluetoothLEDevice");

        // Resolve optional GATT members separately so older Windows builds can still report links.
        static class Gatt
        {
            internal static readonly Type Cache = Bluetooth("BluetoothCacheMode");
            internal static readonly object Uncached = Enum.Parse(Cache, "Uncached");
            internal static readonly object Cached = Enum.Parse(Cache, "Cached");
            internal static readonly object Battery = Get(Bluetooth(Profile + "GattServiceUuids"), null, "Battery");
            internal static readonly object Level = Get(Bluetooth(Profile + "GattCharacteristicUuids"), null, "BatteryLevel");
            internal static readonly Type Service = Bluetooth(Profile + "GattDeviceService");
            internal static readonly Type Characteristic = Bluetooth(Profile + "GattCharacteristic");
            internal static readonly Type Reader = Type.GetType(
                "Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType=WindowsRuntime", true);
            internal static readonly Type Buffer = Type.GetType(
                "Windows.Storage.Streams.IBuffer, Windows.Storage.Streams, ContentType=WindowsRuntime", true);
        }

        static object Get(Type type, object instance, string name)
        {
            return type.GetProperty(name).GetValue(instance, null);
        }

        // Use the declared WinRT return type, even when the runtime object is a COM proxy.
        sealed class Pending
        {
            readonly object operation;
            readonly Task task;
            internal readonly Type ResultType;

            internal Pending(MethodInfo method, object target, params object[] args)
            {
                ResultType = method.ReturnType.GetGenericArguments()[0];
                operation = method.Invoke(target, args);
                task = (Task)AsTask.MakeGenericMethod(ResultType).Invoke(null, new[] { operation });
            }

            static object Result(Task completed)
            {
                return Get(completed.GetType(), completed, "Result");
            }

            public object Wait(int ms)
            {
                if (task.Wait(ms)) return Result(task);
                // A device or a set of services can still arrive after cancellation.
                task.ContinueWith(delegate(Task late) {
                    if (late.IsFaulted) { late.Exception.Handle(delegate { return true; }); return; }
                    if (late.IsCanceled) return;
                    object value = Result(late);
                    if (value != null && ResultType.Name == "GattDeviceServicesResult")
                        foreach (object service in (IEnumerable)Get(ResultType, value, "Services")) Release(service);
                    Release(value);
                });
                try { Cancel.Invoke(operation, null); }
                catch (Exception) { /* Already completed or disconnected. */ }
                throw new TimeoutException();
            }
        }

        // Every step gets one uncached attempt and one cached retry within the same snapshot budget.
        static List<object> ReadGatt(object target, Type type, string methodName, object uuid,
                                     string property, Stopwatch clock, int first, int retry)
        {
            var items = new List<object>();
            MethodInfo method = type.GetMethod(methodName, uuid == null
                ? new[] { Gatt.Cache } : new[] { typeof(Guid), Gatt.Cache });
            for (int i = 0; i < 2 && items.Count == 0; ++i)
            {
                if (GattMs - clock.ElapsedMilliseconds <= 100) break;
                object mode = i == 0 ? Gatt.Uncached : Gatt.Cached;
                try
                {
                    var pending = new Pending(method, target,
                        uuid == null ? new[] { mode } : new[] { uuid, mode });
                    object result = pending.Wait(Remaining(clock.ElapsedMilliseconds, GattMs, i == 0 ? first : retry));
                    if (result == null || Get(pending.ResultType, result, "Status").ToString() != "Success") continue;
                    object value = Get(pending.ResultType, result, property);
                    if (value == null) continue;
                    if (uuid != null)
                    {
                        foreach (object item in (IEnumerable)value) items.Add(item);
                    }
                    else if ((uint)Get(Gatt.Buffer, value, "Length") > 0) items.Add(value);
                }
                catch (Exception) { /* Optional read failed. Keep any services acquired for disposal. */ }
            }
            return items;
        }

        static int? Battery(object device, Stopwatch clock)
        {
            if (GattMs - clock.ElapsedMilliseconds <= 100) return null;
            var services = ReadGatt(device, LE, "GetGattServicesForUuidAsync", Gatt.Battery,
                                    "Services", clock, 1800, 1200);
            try
            {
                foreach (object service in services)
                {
                    foreach (object ch in ReadGatt(service, Gatt.Service, "GetCharacteristicsForUuidAsync",
                                                   Gatt.Level, "Characteristics", clock, 1200, 1000))
                    {
                        foreach (object buffer in ReadGatt(ch, Gatt.Characteristic, "ReadValueAsync",
                                                          null, "Value", clock, 1200, 1000))
                        {
                            object reader = Gatt.Reader.GetMethod("FromBuffer").Invoke(null, new[] { buffer });
                            try
                            {
                                int level = (byte)Gatt.Reader.GetMethod("ReadByte").Invoke(reader, null);
                                if (level <= 100) return level;
                            }
                            finally { Release(reader); }
                        }
                    }
                }
            }
            finally { foreach (object service in services) Release(service); }
            return null;
        }

        internal static void Query(Request request, Response response)
        {
            var pending = new Pending[request.roots.Length];
            for (int i = 0; i < pending.Length; ++i)
            {
                Root root = request.roots[i];
                var row = new Row { addr = root.mac, le = root.le };
                response.aep.Add(row);
                Type type = root.le ? LE : Classic;
                try
                {
                    pending[i] = new Pending(type.GetMethod("FromBluetoothAddressAsync", new[] { typeof(ulong) }),
                                             null, Convert.ToUInt64(root.mac, 16));
                }
                catch (Exception ex) { row.err = ex.GetBaseException().GetType().Name; }
            }
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < pending.Length; ++i)
            {
                if (pending[i] == null) continue;
                Row row = response.aep[i];
                object device = null;
                try
                {
                    device = pending[i].Wait(Remaining(clock.ElapsedMilliseconds, ConnectionMs, ConnectionMs));
                    if (device == null) continue;
                    Type type = pending[i].ResultType;
                    row.conn = Get(type, device, "ConnectionStatus").ToString() == "Connected";
                    try
                    {
                        PropertyInfo kind = type.GetProperty(row.le ? "Appearance" : "ClassOfDevice");
                        row.cls = Convert.ToInt32(Get(kind.PropertyType, kind.GetValue(device, null), "RawValue"));
                    }
                    catch (Exception) { row.cls = null; }
                    if (request.allowGatt == true && row.le && row.conn == true && !request.roots[i].hasBat)
                    {
                        try { row.gatt = Battery(device, clock); }
                        catch (Exception) { row.gatt = null; }
                    }
                }
                catch (TimeoutException) { row.err = "timeout"; }
                catch (Exception ex) { row.err = ex.GetBaseException().GetType().Name; }
                finally { Release(device); }
            }
        }
    }

    static string Reply(string json, bool once)
    {
        Request request;
        try { request = Parse(json, once); }
        catch (Exception) { return Encode(new Response { aep_error = "invalid_request" }); }
        var response = new Response();
        if (request.roots.Length > 0)
        {
            try { WinRT.Query(request, response); }
            catch (Exception) { response.aep_error = "winrt_unavailable"; }
        }
        return Encode(response);
    }

    static int SelfTest()
    {
        const string roots = "[{\"mac\":\"00:11:aa:BB:cc:dd\",\"le\":true,\"hasBat\":false}]";
        Request request = Parse("{\"roots\":" + roots + ",\"allowGatt\":false}", false);
        if (request.roots[0].mac != "0011AABBCCDD" || !request.roots[0].le ||
            request.allowGatt != false || Parse(roots, true).allowGatt != true) return 1;
        if (Remaining(4001, ConnectionMs, ConnectionMs) != 0 || Remaining(3900, ConnectionMs, ConnectionMs) != 100 ||
            Remaining(0, GattMs, 1800) != 1800 || Remaining(4300, GattMs, 1200) != 200) return 1;
        var sample = new Response();
        sample.aep.Add(new Row { addr = request.roots[0].mac, conn = true, le = true, cls = 962, gatt = 0 });
        Row roundTrip = Decode<Response>(Encode(sample)).aep[0];
        if (roundTrip.gatt != 0 || roundTrip.conn != true || roundTrip.cls != 962) return 1;
        return Reply("[]", true) == "{\"aep\":[],\"aep_error\":null}" &&
            Reply("{\"roots\":[]}", false) == Reply(null, true) ? 0 : 1;
    }

    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--self-test") return SelfTest();
            using (var output = new StreamWriter(Console.OpenStandardOutput(), Utf8) { AutoFlush = true })
            using (var input = new StreamReader(Console.OpenStandardInput(), Utf8))
            {
                if ((args.Length == 1 || (args.Length == 2 && args[1] == "--stdin")) && args[0] == "--once")
                {
                    output.WriteLine(Reply(args.Length == 2 ? input.ReadLine() :
                        Environment.GetEnvironmentVariable("MYFINDER_BT_ROOTS"), true));
                    return 0;
                }
                int pid;
                if (args.Length != 3 || args[0] != "--serve" || args[1] != "--ppid" ||
                    !Int32.TryParse(args[2], out pid) || pid <= 0) return 2;
                Process parent;
                try { parent = Process.GetProcessById(pid); }
                catch (ArgumentException) { return 0; }
                using (parent)
                {
                    parent.Exited += delegate { Environment.Exit(0); };
                    parent.EnableRaisingEvents = true;
                    if (parent.HasExited) return 0;
                    string line;
                    while ((line = input.ReadLine()) != null) output.WriteLine(Reply(line, false));
                }
                return 0;
            }
        }
        catch (IOException) { return 1; }
        catch (Exception) { Console.Error.WriteLine("Bluetooth bridge unavailable"); return 1; }
    }
}
