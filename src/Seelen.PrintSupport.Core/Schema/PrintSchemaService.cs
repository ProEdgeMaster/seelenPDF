using System.Globalization;
using System.Xml.Linq;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Ipp;
using static Seelen.PrintSupport.Core.Schema.PrintSchemaNames;

namespace Seelen.PrintSupport.Core.Schema;

public sealed record SeelenCapabilityProfile(
    bool AutoRoute = true, bool PdfA = true, bool SilentExport = true, bool Watermark = true);

public sealed record PdcMutationResult(string Xml, int OptionsRemoved, int FeaturesAdded);

public interface IPrintSchemaService
{
    PdcMutationResult ApplySeelenFeatures(string pdcXml, IppSnapshot ipp, SeelenCapabilityProfile profile);
}

public sealed class PrintSchemaService : IPrintSchemaService
{
    private static readonly Dictionary<string, string> SidesMap = new()
    {
        ["OneSided"] = "one-sided",
        ["TwoSidedLongEdge"] = "two-sided-long-edge",
        ["TwoSidedShortEdge"] = "two-sided-short-edge",
    };

    private static readonly Dictionary<string, int> QualityMap = new()
    {
        ["Draft"] = 3, ["Normal"] = 4, ["High"] = 5,
    };

    public PdcMutationResult ApplySeelenFeatures(string pdcXml, IppSnapshot ipp, SeelenCapabilityProfile profile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pdcXml);
        ArgumentNullException.ThrowIfNull(ipp);
        ArgumentNullException.ThrowIfNull(profile);

        var doc = XDocument.Parse(pdcXml, LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new InvalidOperationException("PDC has no root element.");

        if (root.Name == Psf2 + "PrintDeviceCapabilities")
            return ApplyPsf2(doc, root, pdcXml.Length, ipp, profile);
        if (root.Name == Psf + "PrintCapabilities")
            return ApplyPsf1(doc, root, pdcXml.Length, ipp, profile);

        throw new InvalidOperationException($"Unexpected PDC root '{root.Name}'.");
    }

    private static PdcMutationResult ApplyPsf2(
        XDocument doc, XElement root, int inputLength, IppSnapshot ipp, SeelenCapabilityProfile profile)
    {
        EnsureNamespace(root, "psf", PsfUri);
        EnsureNamespace(root, "psf2", Psf2Uri);
        EnsureNamespace(root, "psk", PskUri);
        EnsureNamespace(root, "xsi", XsiUri);
        EnsureNamespace(root, "xsd", XsdUri);
        EnsureNamespace(root, "seelen", SeelenUri);

        int removed = 0;
        removed += PruneOptionsPsf2(root, Psk + "JobDuplexAllDocumentsContiguously",
            localName => ipp.SidesSupported.Count == 0 || !SidesMap.TryGetValue(localName, out var k) || ipp.SidesSupported.Contains(k));
        removed += PruneOptionsPsf2(root, Psk + "PageOutputQuality",
            localName => ipp.PrintQualitySupported.Count == 0 || !QualityMap.TryGetValue(localName, out var q) || ipp.PrintQualitySupported.Contains(q));

        if (ipp.FinishingsSupported.Count > 0)
        {
            bool staple = ipp.FinishingsSupported.Any(f => f == 4 || f is >= 20 and <= 31);
            bool punch = ipp.FinishingsSupported.Any(f => f == 5 || f is >= 70 and <= 99);
            if (!staple) removed += RemoveFeaturePsf2(root, Psk + "JobStapleAllDocuments");
            if (!punch) removed += RemoveFeaturePsf2(root, Psk + "JobHolePunch");
        }

        // Idempotent: drop previous Seelen ParameterDef and Feature nodes before re-adding
        root.Elements().Where(e => e.Name.Namespace == PrintSchemaNames.Seelen).ToList().ForEach(e => e.Remove());

        bool pdfCapable = ipp.DocumentFormatsSupported.Count == 0 ||
                          ipp.DocumentFormatsSupported.Contains("application/pdf", StringComparer.OrdinalIgnoreCase);

        int added = 0;
        if (profile.AutoRoute) { root.Add(BuildTogglePsf2(Features.AutoRoute, defaultOn: true)); added++; }
        if (profile.PdfA && pdfCapable) { root.Add(BuildTogglePsf2(Features.PdfA, defaultOn: false)); added++; }
        if (profile.SilentExport) { root.Add(BuildTogglePsf2(Features.SilentExport, defaultOn: false)); added++; }
        if (profile.Watermark)
        {
            root.Add(BuildTogglePsf2(Features.Watermark, defaultOn: false));
            root.AddFirst(BuildWatermarkParameterPsf2());
            added++;
        }

        var xml = Serialize(doc);
        SeelenPsaEventSource.Log.PdcMutated(removed, added, inputLength, xml.Length);
        return new PdcMutationResult(xml, removed, added);
    }

    private static PdcMutationResult ApplyPsf1(
        XDocument doc, XElement root, int inputLength, IppSnapshot ipp, SeelenCapabilityProfile profile)
    {
        EnsureNamespace(root, "psk", PskUri);
        EnsureNamespace(root, "xsi", XsiUri);
        EnsureNamespace(root, "xsd", XsdUri);
        EnsureNamespace(root, "seelen", SeelenUri);

        int removed = 0;
        removed += PruneOptionsPsf1(root, "psk:JobDuplexAllDocumentsContiguously",
            o => ipp.SidesSupported.Count == 0 || !SidesMap.TryGetValue(StripPrefix(o), out var k) || ipp.SidesSupported.Contains(k));
        removed += PruneOptionsPsf1(root, "psk:PageOutputQuality",
            o => ipp.PrintQualitySupported.Count == 0 || !QualityMap.TryGetValue(StripPrefix(o), out var q) || ipp.PrintQualitySupported.Contains(q));
        if (ipp.FinishingsSupported.Count > 0)
        {
            bool staple = ipp.FinishingsSupported.Any(f => f == 4 || f is >= 20 and <= 31);
            bool punch = ipp.FinishingsSupported.Any(f => f == 5 || f is >= 70 and <= 99);
            if (!staple) removed += RemoveFeaturePsf1(root, "psk:JobStapleAllDocuments");
            if (!punch) removed += RemoveFeaturePsf1(root, "psk:JobHolePunch");
        }

        root.Elements(Psf + "Feature").Where(IsSeelenNamed).ToList().ForEach(e => e.Remove());
        root.Elements(Psf + "ParameterDef").Where(IsSeelenNamed).ToList().ForEach(e => e.Remove());

        bool pdfCapable = ipp.DocumentFormatsSupported.Count == 0 ||
                          ipp.DocumentFormatsSupported.Contains("application/pdf", StringComparer.OrdinalIgnoreCase);
        int added = 0;
        if (profile.AutoRoute) { root.Add(BuildTogglePsf1(Features.AutoRoute, "Auto-route to Seelen Workspace")); added++; }
        if (profile.PdfA && pdfCapable) { root.Add(BuildTogglePsf1(Features.PdfA, "PDF/A archival")); added++; }
        if (profile.SilentExport) { root.Add(BuildTogglePsf1(Features.SilentExport, "Silent export")); added++; }
        if (profile.Watermark)
        {
            root.Add(BuildTogglePsf1(Features.Watermark, "Custom watermark"));
            root.Add(BuildWatermarkParameterPsf1());
            added++;
        }

        var xml = Serialize(doc);
        SeelenPsaEventSource.Log.PdcMutated(removed, added, inputLength, xml.Length);
        return new PdcMutationResult(xml, removed, added);
    }

    private static string Serialize(XDocument doc) =>
        doc.Declaration is null
            ? doc.ToString(SaveOptions.DisableFormatting)
            : doc.Declaration + doc.ToString(SaveOptions.DisableFormatting);

    private static void EnsureNamespace(XElement root, string prefix, string uri)
    {
        if (root.GetPrefixOfNamespace(uri) is null)
            root.SetAttributeValue(XNamespace.Xmlns + prefix, uri);
    }

    private static string StripPrefix(string qname)
    {
        int colon = qname.IndexOf(':', StringComparison.Ordinal);
        return colon >= 0 ? qname[(colon + 1)..] : qname;
    }

    // ---- PSF2 (PrintDeviceCapabilities) helpers ----

    private static int PruneOptionsPsf2(XElement root, XName featureName, Func<string, bool> keep)
    {
        int removed = 0;
        foreach (var feature in root.Elements(featureName).ToList())
        {
            var options = feature.Elements()
                .Where(e => (string?)e.Attribute(Psf2 + "psftype") == "Option")
                .ToList();
            if (options.Count == 0) continue;

            var toRemove = options.Where(o => !keep(o.Name.LocalName)).ToList();
            // PrintDeviceCapabilitiesOM requires at least one option on every Feature
            if (toRemove.Count >= options.Count)
            {
                feature.Remove();
                removed += options.Count;
                continue;
            }

            foreach (var opt in toRemove)
            {
                opt.Remove();
                removed++;
            }

            var remaining = feature.Elements()
                .Where(e => (string?)e.Attribute(Psf2 + "psftype") == "Option")
                .ToList();
            if (remaining.Count > 0 && !remaining.Any(o => (string?)o.Attribute(Psf2 + "default") == "true"))
                remaining[0].SetAttributeValue(Psf2 + "default", "true");
        }
        return removed;
    }

    private static int RemoveFeaturePsf2(XElement root, XName featureName)
    {
        var targets = root.Elements(featureName).ToList();
        targets.ForEach(t => t.Remove());
        return targets.Count;
    }

    private static XElement BuildTogglePsf2(string feature, bool defaultOn) =>
        new(PrintSchemaNames.Seelen + feature,
            new XAttribute(Psf2 + "psftype", "Feature"),
            new XElement(PrintSchemaNames.Seelen + OptionOff,
                new XAttribute(Psf2 + "psftype", "Option"),
                new XAttribute(Psf2 + "default", defaultOn ? "false" : "true")),
            new XElement(PrintSchemaNames.Seelen + OptionOn,
                new XAttribute(Psf2 + "psftype", "Option"),
                new XAttribute(Psf2 + "default", defaultOn ? "true" : "false")));

    private static XElement BuildWatermarkParameterPsf2() =>
        new(PrintSchemaNames.Seelen + Features.WatermarkText,
            new XAttribute(Psf2 + "psftype", "ParameterDef"),
            new XElement(Psf + "DataType",
                new XAttribute(Psf2 + "psftype", "Property"),
                new XAttribute(Xsi + "type", "xsd:QName"),
                "xsd:string"),
            new XElement(Psf + "DefaultValue",
                new XAttribute(Psf2 + "psftype", "Property"),
                new XAttribute(Xsi + "type", "xsd:string"),
                WatermarkEmptySentinel),
            new XElement(Psf + "UnitType",
                new XAttribute(Psf2 + "psftype", "Property"),
                new XAttribute(Xsi + "type", "xsd:string"),
                "characters"),
            new XElement(Psf + "MinLength",
                new XAttribute(Psf2 + "psftype", "Property"),
                new XAttribute(Xsi + "type", "xsd:integer"),
                "0"),
            new XElement(Psf + "MaxLength",
                new XAttribute(Psf2 + "psftype", "Property"),
                new XAttribute(Xsi + "type", "xsd:integer"),
                WatermarkMaxLength.ToString(CultureInfo.InvariantCulture)));

    // ---- PSF1 (PrintCapabilities) helpers ----

    private static bool IsSeelenNamed(XElement e)
        => ((string?)e.Attribute("name"))?.StartsWith("seelen:", StringComparison.Ordinal) == true;

    private static int PruneOptionsPsf1(XElement root, string featureName, Func<string, bool> keep)
    {
        int removed = 0;
        foreach (var feature in root.Elements(Psf + "Feature").Where(f => (string?)f.Attribute("name") == featureName))
        {
            foreach (var option in feature.Elements(Psf + "Option").ToList())
            {
                var name = (string?)option.Attribute("name") ?? "";
                if (!keep(name)) { option.Remove(); removed++; }
            }
        }
        return removed;
    }

    private static int RemoveFeaturePsf1(XElement root, string featureName)
    {
        var targets = root.Elements(Psf + "Feature").Where(f => (string?)f.Attribute("name") == featureName).ToList();
        targets.ForEach(t => t.Remove());
        return targets.Count;
    }

    private static XElement StringPropertyPsf1(string name, string value) =>
        new(Psf + "Property", new XAttribute("name", name),
            new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:string"), value));

    private static XElement BuildTogglePsf1(string feature, string displayName) =>
        new(Psf + "Feature",
            new XAttribute("name", "seelen:" + feature),
            new XElement(Psf + "Property", new XAttribute("name", "psf:SelectionType"),
                new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:QName"), "psk:PickOne")),
            StringPropertyPsf1("psf:DisplayName", displayName),
            new XElement(Psf + "Option", new XAttribute("name", "seelen:" + OptionOff),
                StringPropertyPsf1("psf:DisplayName", "Off")),
            new XElement(Psf + "Option", new XAttribute("name", "seelen:" + OptionOn),
                StringPropertyPsf1("psf:DisplayName", "On")));

    private static XElement BuildWatermarkParameterPsf1() =>
        new(Psf + "ParameterDef", new XAttribute("name", "seelen:" + Features.WatermarkText),
            new XElement(Psf + "Property", new XAttribute("name", "psf:DataType"),
                new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:QName"), "xsd:string")),
            new XElement(Psf + "Property", new XAttribute("name", "psf:UnitType"),
                new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:string"), "characters")),
            new XElement(Psf + "Property", new XAttribute("name", "psf:DefaultValue"),
                new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:string"), WatermarkEmptySentinel)),
            new XElement(Psf + "Property", new XAttribute("name", "psf:MinLength"),
                new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:integer"), "0")),
            new XElement(Psf + "Property", new XAttribute("name", "psf:MaxLength"),
                new XElement(Psf + "Value", new XAttribute(Xsi + "type", "xsd:integer"), WatermarkMaxLength.ToString(CultureInfo.InvariantCulture))),
            StringPropertyPsf1("psf:DisplayName", "Watermark text"));
}
