namespace SharpTS.Runtime.BuiltIns.Modules;

/// <summary>Ordered primitive:dns constants shared by the checker, interpreter and IL emitter.</summary>
internal static class DnsConstants
{
    public static IReadOnlyDictionary<string, object> Values { get; } = Create();

    private static IReadOnlyDictionary<string, object> Create()
    {
        IDictionary<string, object> values = new OrderedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["ADDRCONFIG"] = 1d,
            ["V4MAPPED"] = 2d,
            ["ALL"] = 4d
        };

        string[] errors =
        [
            "NODATA", "FORMERR", "SERVFAIL", "NOTFOUND", "NOTIMP", "REFUSED",
            "BADQUERY", "BADNAME", "BADFAMILY", "BADRESP", "CONNREFUSED", "TIMEOUT",
            "EOF", "FILE", "NOMEM", "DESTRUCTION", "BADSTR", "BADFLAGS",
            "NONAME", "BADHINTS", "NOTINITIALIZED", "LOADIPHLPAPI", "ADDRGETNETWORKPARAMS", "CANCELLED"
        ];
        foreach (var name in errors)
            values.Add(name, "E" + name);

        return values.AsReadOnly();
    }
}
