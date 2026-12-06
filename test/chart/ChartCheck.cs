#:package YamlDotNet
// Checks for the Helm chart (charts/hypervolume-csi), run by test/chart/check-equivalence.sh and check-chart.sh.
// A .NET file-based app: `dotnet run test/chart/ChartCheck.cs -- <command> ...`.
//
//   equivalence <plain.yaml> <chart.yaml>
//       The same objects (kind/namespace/name) with the same content after removing exactly what the chart adds on
//       purpose (Allowed below). Exit 1 with every difference listed.
//   rbac <chart.yaml> <provisioner-rbac.yaml> <resizer-rbac.yaml>
//       The chart's RBAC rules against the pinned sidecars' upstream rbac.yaml: any permission upstream doesn't
//       grant fails; permissions upstream grants that the chart leaves out must be exactly ExpectedOmissions.
//   args <rendered.yaml> <kind> <name> <container>
//       Prints that container's args, one per line.
//   ocfs2-onoff <off.yaml> <on.yaml>
//       Plan 07: the render with ocfs2.enabled=true minus the OCFS2 templates (templates/ocfs2-*.yaml) must equal the
//       render with ocfs2.enabled=false byte for byte, document by document; the on render must have the OCFS2 objects
//       and none of them may carry the existing driver's app.kubernetes.io/name.
//   rbac-ocfs2 <chart.yaml> <provisioner-rbac.yaml> <resizer-rbac.yaml>
//       The OCFS2 driver's RBAC (rendered with ocfs2.enabled): no permission beyond the pinned sidecars' upstream rbac.yaml.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

return args switch
{
    ["equivalence", var plain, var chart] => Equivalence(plain, chart),
    ["rbac", var chart, var provisioner, var resizer] => Rbac(chart, provisioner, resizer),
    ["args", var file, var kind, var name, var container] => PrintArgs(file, kind, name, container),
    ["ocfs2-onoff", var off, var on] => Ocfs2OnOff(off, on),
    ["rbac-ocfs2", var chart, var provisioner, var resizer] => RbacOcfs2(chart, provisioner, resizer),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("Usage: ChartCheck.cs equivalence <plain.yaml> <chart.yaml> | rbac <chart.yaml> <provisioner-rbac.yaml> <resizer-rbac.yaml> | args <rendered.yaml> <kind> <name> <container> | ocfs2-onoff <off.yaml> <on.yaml> | rbac-ocfs2 <chart.yaml> <provisioner-rbac.yaml> <resizer-rbac.yaml>");
    return 2;
}

// ---------------------------------------------------------------------------------------------------------------------
// equivalence

static int Equivalence(string plainPath, string chartPath)
{
    var plain = Objects(plainPath);
    var chart = Objects(chartPath);
    var problems = new List<string>();

    foreach (var key in plain.Keys.Except(chart.Keys).Order(StringComparer.Ordinal))
    {
        problems.Add($"{key}: only in the plain manifests");
    }

    foreach (var key in chart.Keys.Except(plain.Keys).Order(StringComparer.Ordinal))
    {
        problems.Add($"{key}: only in the chart");
    }

    foreach (var key in plain.Keys.Intersect(chart.Keys).Order(StringComparer.Ordinal))
    {
        var chartObject = chart[key];
        problems.AddRange(Allowed.Apply(key, chartObject));
        Diff(key, plain[key], chartObject, problems);
    }

    foreach (var problem in problems)
    {
        Console.WriteLine($"DIFF {problem}");
    }

    Console.WriteLine(problems.Count == 0
        ? $"OK: {plain.Count} objects, the chart and the plain manifests are equivalent"
        : $"FAILED: {problems.Count} difference(s) between the chart and the plain manifests");
    return problems.Count == 0 ? 0 : 1;
}

static void Diff(string path, object? plain, object? chart, List<string> problems)
{
    switch (plain, chart)
    {
        case (SortedDictionary<string, object?> p, SortedDictionary<string, object?> c):
            foreach (var k in p.Keys.Union(c.Keys).Order(StringComparer.Ordinal))
            {
                var hasP = p.TryGetValue(k, out var pv);
                var hasC = c.TryGetValue(k, out var cv);
                if (!hasP)
                {
                    problems.Add($"{path}.{k}: only in the chart ({Show(cv)})");
                }
                else if (!hasC)
                {
                    problems.Add($"{path}.{k}: only in the plain manifests ({Show(pv)})");
                }
                else
                {
                    Diff($"{path}.{k}", pv, cv, problems);
                }
            }

            break;
        case (List<object?> p, List<object?> c):
            if (p.Count != c.Count)
            {
                problems.Add($"{path}: {p.Count} items in the plain manifests, {c.Count} in the chart: {Show(p)} vs {Show(c)}");
                break;
            }

            for (var i = 0; i < p.Count; i++)
            {
                Diff($"{path}[{i}]", p[i], c[i], problems);
            }

            break;
        default:
            if (!Equals(plain, chart))
            {
                problems.Add($"{path}: plain {Show(plain)}, chart {Show(chart)}");
            }

            break;
    }
}

static string Show(object? value) => value switch
{
    null => "null",
    string s => $"\"{s}\"",
    SortedDictionary<string, object?> d => "{" + string.Join(", ", d.Select(kv => $"{kv.Key}: {Show(kv.Value)}")) + "}",
    List<object?> l => "[" + string.Join(", ", l.Select(Show)) + "]",
    bool b => b ? "true" : "false",
    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
};

// ---------------------------------------------------------------------------------------------------------------------
// ocfs2-onoff, rbac-ocfs2 (plan 07)

static int Ocfs2OnOff(string offPath, string onPath)
{
    static bool IsOcfs2(string source) => source.Contains("/templates/ocfs2-", StringComparison.Ordinal);
    var off = RawDocuments(offPath);
    var on = RawDocuments(onPath);
    var problems = new List<string>();
    problems.AddRange(off.Where(d => IsOcfs2(d.Source)).Select(d => $"{d.Source}: rendered with ocfs2.enabled=false"));
    var existing = on.Where(d => !IsOcfs2(d.Source)).ToList();
    var ocfs2 = on.Where(d => IsOcfs2(d.Source)).ToList();
    if (existing.Count != off.Count)
    {
        problems.Add($"{off.Count} documents with ocfs2 off, {existing.Count} non-OCFS2 documents with it on");
    }

    for (var i = 0; i < Math.Min(existing.Count, off.Count); i++)
    {
        if (existing[i].Text != off[i].Text)
        {
            problems.Add($"{off[i].Source}: differs with ocfs2.enabled=true");
        }
    }

    if (ocfs2.Count == 0)
    {
        problems.Add("the ocfs2.enabled=true render has no OCFS2 objects");
    }

    problems.AddRange(ocfs2.Where(d => d.Text.Contains("app.kubernetes.io/name: hypervolume-csi\n", StringComparison.Ordinal))
        .Select(d => $"{d.Source}: an OCFS2 object carries app.kubernetes.io/name: hypervolume-csi (existing selectors would match it)"));
    foreach (var problem in problems)
    {
        Console.WriteLine($"DIFF {problem}");
    }

    Console.WriteLine(problems.Count == 0
        ? $"OK: the {off.Count} existing documents render byte-identically with ocfs2.enabled true and false ({ocfs2.Count} OCFS2 documents added)"
        : $"FAILED: {problems.Count} problem(s)");
    return problems.Count == 0 ? 0 : 1;
}

/// <summary>helm template output split into documents, each with its <c># Source:</c> path, in order; empty documents dropped.</summary>
static List<(string Source, string Text)> RawDocuments(string path)
{
    var documents = new List<(string, string)>();
    foreach (var raw in File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n---\n"))
    {
        var text = raw.StartsWith("---\n", StringComparison.Ordinal) ? raw[4..] : raw;
        var source = text.Split('\n').FirstOrDefault(l => l.StartsWith("# Source: ", StringComparison.Ordinal))?["# Source: ".Length..];
        if (source is not null && text.Split('\n').Any(l => l.Length > 0 && !l.StartsWith('#')))
        {
            documents.Add((source, text.TrimEnd('\n')));
        }
    }

    return documents;
}

static int RbacOcfs2(string chartPath, string provisionerPath, string resizerPath)
{
    var chart = Objects(chartPath);
    var problems = new List<string>();
    foreach (var (sidecar, upstreamPath, roles) in new[]
    {
        ("external-provisioner", provisionerPath, new[] { "ClusterRole//hypervolume-ocfs2-node", "Role/*/hypervolume-ocfs2-node-leases" }),
        ("external-resizer", resizerPath, new[] { "ClusterRole//hypervolume-ocfs2-resizer", "Role/*/hypervolume-ocfs2-resizer-leader-election" }),
    })
    {
        var granted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var (kind, ns, name) = (role.Split('/')[0], role.Split('/')[1], role.Split('/')[2]);
            var match = chart.Where(o => o.Key.StartsWith($"{kind}/", StringComparison.Ordinal) && o.Key.EndsWith($"/{name}", StringComparison.Ordinal)
                                          && (ns == "*" || o.Key == $"{kind}/{ns}/{name}")).ToList();
            if (match.Count != 1)
            {
                problems.Add($"{sidecar}: the chart has {match.Count} {kind} {name}");
                continue;
            }

            granted.UnionWith(Permissions(match[0].Value));
        }

        var upstream = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var o in Objects(upstreamPath).Values.Where(o => Get(o, "kind") is "ClusterRole" or "Role"))
        {
            upstream.UnionWith(Permissions(o));
        }

        problems.AddRange(granted.Except(upstream).Select(a => $"{sidecar} (OCFS2): the chart grants {a}, which upstream's rbac.yaml doesn't"));
        Console.WriteLine($"{sidecar} (OCFS2): {granted.Count} permissions, all within upstream's {upstream.Count}");
    }

    // The OCFS2 resizer's leader-election Role reaches only its own Lease (create can't be narrowed by name).
    const string ResizerLease = "external-resizer-ocfs2-hypervolume-io";
    if (chart.Where(o => o.Key.StartsWith("Role/", StringComparison.Ordinal) && o.Key.EndsWith("/hypervolume-ocfs2-resizer-leader-election", StringComparison.Ordinal))
            .Select(o => o.Value).FirstOrDefault() is { } election && Get(election, "rules") is List<object?> electionRules)
    {
        var before = problems.Count;
        foreach (var rule in electionRules.OfType<SortedDictionary<string, object?>>())
        {
            var verbs = Strings(Get(rule, "verbs")).ToList();
            var names = Strings(Get(rule, "resourceNames")).ToList();
            if (verbs.SequenceEqual(["create"]) ? names.Count != 0 : !names.SequenceEqual([ResizerLease]))
            {
                problems.Add($"external-resizer (OCFS2): leader-election rule [{string.Join(",", verbs)}] isn't limited to resourceNames [{ResizerLease}] (create alone may stand unrestricted)");
            }
        }

        if (problems.Count == before)
        {
            Console.WriteLine($"external-resizer (OCFS2): leader election limited to the Lease {ResizerLease}");
        }
    }

    foreach (var problem in problems)
    {
        Console.WriteLine($"RBAC {problem}");
    }

    Console.WriteLine(problems.Count == 0 ? "OK: the OCFS2 RBAC grants nothing beyond the pinned sidecars' upstream RBAC" : $"FAILED: {problems.Count} RBAC problem(s)");
    return problems.Count == 0 ? 0 : 1;
}

// ---------------------------------------------------------------------------------------------------------------------
// rbac

static int Rbac(string chartPath, string provisionerPath, string resizerPath)
{
    var chart = Objects(chartPath);
    var problems = new List<string>();
    var checks = new[]
    {
        (Sidecar: "external-provisioner", Upstream: provisionerPath, Roles: new[] { "ClusterRole//hypervolume-csi-node" }),
        (Sidecar: "external-resizer", Upstream: resizerPath, Roles: new[] { "ClusterRole//hypervolume-csi-resizer", "Role/*/hypervolume-csi-resizer-leader-election" }),
    };

    foreach (var (sidecar, upstreamPath, roles) in checks)
    {
        var granted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var (kind, ns, name) = (role.Split('/')[0], role.Split('/')[1], role.Split('/')[2]);
            var match = chart.Where(o => o.Key.StartsWith($"{kind}/", StringComparison.Ordinal) && o.Key.EndsWith($"/{name}", StringComparison.Ordinal)
                                          && (ns == "*" || o.Key == $"{kind}/{ns}/{name}")).ToList();
            if (match.Count != 1)
            {
                problems.Add($"{sidecar}: the chart has {match.Count} {kind} {name}");
                continue;
            }

            granted.UnionWith(Permissions(match[0].Value));
        }

        var upstream = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var o in Objects(upstreamPath).Values)
        {
            if (Get(o, "kind") is "ClusterRole" or "Role")
            {
                upstream.UnionWith(Permissions(o));
            }
        }

        var additions = granted.Except(upstream).ToList();
        var omissions = upstream.Except(granted).ToList();
        var expected = ExpectedOmissions.For(sidecar);
        Console.WriteLine($"{sidecar}: {granted.Count} permissions in the chart, {upstream.Count} upstream, {omissions.Count} omitted");
        foreach (var a in additions)
        {
            problems.Add($"{sidecar}: the chart grants {a}, which upstream's rbac.yaml doesn't");
        }

        foreach (var o in omissions.Except(expected.Keys))
        {
            problems.Add($"{sidecar}: upstream grants {o}, which the chart leaves out without a recorded reason (new in this sidecar version? add it or record it in ExpectedOmissions)");
        }

        foreach (var o in expected.Keys.Except(omissions))
        {
            problems.Add($"{sidecar}: {o} is recorded as omitted but isn't (upstream dropped it, or the chart grants it now): update ExpectedOmissions");
        }

        foreach (var o in omissions.Intersect(expected.Keys))
        {
            Console.WriteLine($"  omitted {o}: {expected[o]}");
        }
    }

    foreach (var problem in problems)
    {
        Console.WriteLine($"RBAC {problem}");
    }

    Console.WriteLine(problems.Count == 0 ? "OK: no permission beyond the pinned sidecars' upstream RBAC" : $"FAILED: {problems.Count} RBAC problem(s)");
    return problems.Count == 0 ? 0 : 1;
}

static IEnumerable<string> Permissions(SortedDictionary<string, object?> role)
{
    if (Get(role, "rules") is not List<object?> rules)
    {
        yield break;
    }

    foreach (var rule in rules.OfType<SortedDictionary<string, object?>>())
    {
        var groups = Strings(Get(rule, "apiGroups"));
        var resources = Strings(Get(rule, "resources"));
        var verbs = Strings(Get(rule, "verbs"));
        foreach (var g in groups)
        {
            foreach (var r in resources)
            {
                foreach (var v in verbs)
                {
                    yield return $"{(g.Length == 0 ? "core" : g)}/{r} {v}";
                }
            }
        }
    }
}

static List<string> Strings(object? value) => value is List<object?> list ? list.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "").ToList() : [];

// ---------------------------------------------------------------------------------------------------------------------
// args

static int PrintArgs(string file, string kind, string name, string container)
{
    var match = Objects(file).Where(o => o.Key.StartsWith($"{kind}/", StringComparison.Ordinal) && o.Key.EndsWith($"/{name}", StringComparison.Ordinal)).ToList();
    if (match.Count != 1)
    {
        Console.Error.WriteLine($"{kind} {name}: {match.Count} found in {file}");
        return 1;
    }

    var containers = Get(match[0].Value, "spec", "template", "spec", "containers") as List<object?> ?? [];
    var found = containers.OfType<SortedDictionary<string, object?>>().FirstOrDefault(c => Get(c, "name") as string == container);
    if (found is null)
    {
        Console.Error.WriteLine($"{kind} {name}: no container {container}");
        return 1;
    }

    foreach (var arg in Strings(Get(found, "args")))
    {
        Console.WriteLine(arg);
    }

    return 0;
}

// ---------------------------------------------------------------------------------------------------------------------
// YAML: every document as plain dictionaries/lists/scalars, keyed by kind/namespace/name.

static Dictionary<string, SortedDictionary<string, object?>> Objects(string path)
{
    var stream = new YamlStream();
    using (var reader = new StreamReader(path, Encoding.UTF8))
    {
        stream.Load(reader);
    }

    var result = new Dictionary<string, SortedDictionary<string, object?>>(StringComparer.Ordinal);
    foreach (var document in stream.Documents)
    {
        if (ToObject(document.RootNode) is not SortedDictionary<string, object?> o)
        {
            continue; // an empty document (a template that rendered nothing)
        }

        var key = $"{Get(o, "kind")}/{Get(o, "metadata", "namespace")}/{Get(o, "metadata", "name")}";
        if (!result.TryAdd(key, o))
        {
            throw new InvalidOperationException($"{path}: {key} appears twice");
        }
    }

    return result;
}

static object? ToObject(YamlNode node) => node switch
{
    YamlMappingNode map => new SortedDictionary<string, object?>(
        map.Children.ToDictionary(kv => ((YamlScalarNode)kv.Key).Value ?? "", kv => ToObject(kv.Value)), StringComparer.Ordinal),
    YamlSequenceNode seq => seq.Children.Select(ToObject).ToList(),
    YamlScalarNode scalar => Scalar(scalar),
    _ => throw new InvalidOperationException($"unsupported YAML node {node.NodeType}"),
};

// Plain scalars resolve as YAML 1.1 does for Kubernetes (sigs.k8s.io/yaml): null, booleans, integers (a leading 0 is
// octal: defaultMode 0400 = 256), floats; quoted scalars stay strings.
static object? Scalar(YamlScalarNode scalar)
{
    var text = scalar.Value ?? "";
    if (scalar.Style is ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted or ScalarStyle.Literal or ScalarStyle.Folded)
    {
        return text;
    }

    if (text is "" or "~" or "null" or "Null" or "NULL")
    {
        return null;
    }

    if (text is "true" or "True" or "TRUE")
    {
        return true;
    }

    if (text is "false" or "False" or "FALSE")
    {
        return false;
    }

    if (Regex.IsMatch(text, "^0o?[0-7]+$") && text != "0")
    {
        return System.Convert.ToInt64(text.TrimStart('0', 'o'), 8);
    }

    if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
    {
        return integer;
    }

    if (Regex.IsMatch(text, @"^[-+]?(\d+\.\d*|\.\d+)([eE][-+]?\d+)?$")
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
    {
        return number;
    }

    return text;
}

static object? Get(object? node, params string[] path)
{
    foreach (var step in path)
    {
        if (node is not SortedDictionary<string, object?> map || !map.TryGetValue(step, out node))
        {
            return null;
        }
    }

    return node;
}

// ---------------------------------------------------------------------------------------------------------------------
// The whitelist: everything the chart adds to the plain manifests on purpose.

internal static class Allowed
{
    /// <summary>Helm's bookkeeping labels on every object's metadata (never on pod templates or selectors).</summary>
    private static readonly string[] HelmLabels =
        ["helm.sh/chart", "app.kubernetes.io/managed-by", "app.kubernetes.io/instance", "app.kubernetes.io/version"];

    /// <summary>Kept on uninstall: the CSIDriver (kubelet needs it to unmount) and, with namespace.create, the namespace.</summary>
    private static readonly string[] KeepKinds = ["CSIDriver", "Namespace"];

    /// <summary>Removes what the chart may add; returns problems when an expected addition is missing.</summary>
    public static IEnumerable<string> Apply(string key, SortedDictionary<string, object?> chartObject)
    {
        var metadata = (SortedDictionary<string, object?>)chartObject["metadata"]!;
        if (metadata.GetValueOrDefault("labels") is SortedDictionary<string, object?> labels)
        {
            foreach (var label in HelmLabels)
            {
                if (!labels.Remove(label))
                {
                    yield return $"{key}: the chart's {label} label is missing";
                }
            }
        }
        else
        {
            yield return $"{key}: the chart's object has no labels";
        }

        var kind = (string?)chartObject["kind"];
        if (KeepKinds.Contains(kind) && metadata.GetValueOrDefault("annotations") is SortedDictionary<string, object?> annotations)
        {
            if (annotations.GetValueOrDefault("helm.sh/resource-policy") as string != "keep")
            {
                yield return $"{key}: helm.sh/resource-policy: keep is missing";
            }

            annotations.Remove("helm.sh/resource-policy");
            if (annotations.Count == 0)
            {
                metadata.Remove("annotations");
            }
        }
        else if (KeepKinds.Contains(kind))
        {
            yield return $"{key}: helm.sh/resource-policy: keep is missing";
        }
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// Upstream permissions the chart leaves out, with the reason (the rbac-*.yaml headers say the same).

internal static class ExpectedOmissions
{
    public static IReadOnlyDictionary<string, string> For(string sidecar) => sidecar switch
    {
        "external-provisioner" => Provisioner,
        "external-resizer" => Resizer,
        _ => throw new ArgumentOutOfRangeException(nameof(sidecar)),
    };

    private const string Snapshots = "no snapshot support; --snapshot-orphan-sweep-interval=0";
    private const string Attachments = "attachRequired: false (no PUBLISH_UNPUBLISH_VOLUME)";
    private const string LeaderElection = "no leader election in --node-deployment mode";
    private const string Capacity = "capacity tracking is Stage 13 (no --enable-capacity)";

    private static readonly Dictionary<string, string> Provisioner = new(StringComparer.Ordinal)
    {
        ["snapshot.storage.k8s.io/volumesnapshots get"] = Snapshots,
        ["snapshot.storage.k8s.io/volumesnapshots list"] = Snapshots,
        ["snapshot.storage.k8s.io/volumesnapshots watch"] = Snapshots,
        ["snapshot.storage.k8s.io/volumesnapshots update"] = Snapshots,
        ["snapshot.storage.k8s.io/volumesnapshotcontents get"] = Snapshots,
        ["snapshot.storage.k8s.io/volumesnapshotcontents list"] = Snapshots,
        ["storage.k8s.io/volumeattachments get"] = Attachments,
        ["storage.k8s.io/volumeattachments list"] = Attachments,
        ["storage.k8s.io/volumeattachments watch"] = Attachments,
        ["coordination.k8s.io/leases get"] = LeaderElection,
        ["coordination.k8s.io/leases watch"] = LeaderElection,
        ["coordination.k8s.io/leases list"] = LeaderElection,
        ["coordination.k8s.io/leases delete"] = LeaderElection,
        ["coordination.k8s.io/leases update"] = LeaderElection,
        ["coordination.k8s.io/leases create"] = LeaderElection,
        ["storage.k8s.io/csistoragecapacities get"] = Capacity,
        ["storage.k8s.io/csistoragecapacities list"] = Capacity,
        ["storage.k8s.io/csistoragecapacities watch"] = Capacity,
        ["storage.k8s.io/csistoragecapacities create"] = Capacity,
        ["storage.k8s.io/csistoragecapacities update"] = Capacity,
        ["storage.k8s.io/csistoragecapacities patch"] = Capacity,
        ["storage.k8s.io/csistoragecapacities delete"] = Capacity,
        ["core/pods get"] = Capacity + " (owner reference lookup)",
        ["apps/replicasets get"] = Capacity + " (owner reference lookup)",
    };

    private static readonly Dictionary<string, string> Resizer = new(StringComparer.Ordinal);
}
