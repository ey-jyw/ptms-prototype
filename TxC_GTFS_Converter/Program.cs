// Program.cs  (TxC → GTFS, BODS-friendly, VJ TimingLinks + JPStopPoint map)
// Build: .NET 6/7/8/9 console app (no external packages)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

// --- Add this helper class (after using directives) ---
static class Logger
{
    private static readonly object _lock = new();
    private static StreamWriter? _writer;
    private static bool _enabled = false;

    public static void Init(string? logFilePath, bool enabled = true)
    {
        _enabled = enabled;
        if (!enabled) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(logFilePath))
            {
                _writer = new StreamWriter(logFilePath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                Log($"[logger] started -> {logFilePath}");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[logger] init failed: {ex.Message}");
            _enabled = false;
        }
    }

    public static void Log(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        Console.WriteLine(line);
        if (!_enabled) return;
        lock (_lock)
        {
            _writer?.WriteLine(line);
        }
    }

    public static void Close()
    {
        try { _writer?.Dispose(); } catch { /* ignore */ }
        _writer = null;
    }
}


class Program
{
    // txc2gtfs <datasetId> <outputPath> [--api-key KEY] [--query-auth true|false] [--header-auth true|false]
    static async Task<int> Main(string[] args)
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

        if (args.Length < 2 || args.Contains("--help") || args.Contains("-h"))
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  txc2gtfs <datasetId> <outputPath> <api-key> [--query-auth true|false] [--header-auth true|false]");
            Console.WriteLine("Example: txc2gtfs 12769 C:\\feeds\\out ABC123");
            return 1;
        }

        var datasetId = args[0];
        var outputPath = args[1];
        var apiKey = args[2];
        var opts = ParseOptions(args.Skip(2));
        var queryAuth = opts.TryGetValue("--query-auth", out var q) ? ParseBool(q, true) : true;
        var headerAuth = opts.TryGetValue("--header-auth", out var h) ? ParseBool(h, false) : false;

        var logPath = Path.Combine(outputPath, "debug.log");
        Logger.Init(logPath, enabled: true);
        Logger.Log($"txc2gtfs start | dataset={datasetId} | out={outputPath} | queryAuth={queryAuth} | headerAuth={headerAuth}");

        try
        {
            Logger.Log("creating output directory");
            Directory.CreateDirectory(outputPath);

            var downloader = new BodsDownloader(apiKey, queryAuth, headerAuth);
            Logger.Log($"downloading dataset {datasetId} … temp dir will be created");

            var tmpDir = Path.Combine(Path.GetTempPath(), $"txc_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);

            var txcPaths = await downloader.DownloadDatasetAsync(datasetId, tmpDir);
            if (txcPaths.Count == 0)
            {
                Console.Error.WriteLine("ERROR: No TransXChange XML files found in the dataset.");
                return 2;
            }

            Logger.Log($"download complete; {txcPaths.Count} TxC file(s) found");


            // Save raw TxC for debugging
            var rawOut = Path.Combine(outputPath, "txc_raw");
            Directory.CreateDirectory(rawOut);
            foreach (var p in txcPaths) File.Copy(p, Path.Combine(rawOut, Path.GetFileName(p)), true);
            Logger.Log($"saving raw TxC to {rawOut}");

            Logger.Log($"parsing {txcPaths.Count} TxC file(s) …");
            var converter = new TxcToGtfsConverter();
            var gtfs = converter.Convert(txcPaths,
                debugSummaryOut: Path.Combine(outputPath, "txc_parse_summary.txt"),
                missingStopCoordsOut: Path.Combine(outputPath, "stops_missing_coords.csv"));

            Logger.Log("writing GTFS files …");
            new GtfsWriter(outputPath).Write(gtfs);

            // Zip the GTFS .txt files into one archive in the output directory
            try
            {
                var zipName = $"gtfs_{datasetId}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
                var zipPath = Path.Combine(outputPath, zipName);
                Logger.Log($"zipping GTFS files -> {zipPath}");

                // ensure any old file with same name is removed
                if (File.Exists(zipPath)) File.Delete(zipPath);

                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    foreach (var txt in Directory.EnumerateFiles(outputPath, "*.txt", SearchOption.TopDirectoryOnly))
                    {
                        var entryName = Path.GetFileName(txt);
                        zip.CreateEntryFromFile(txt, entryName, CompressionLevel.Optimal);
                    }
                }

                Logger.Log($"zip complete: {zipPath}");
            }
            catch (Exception exZip)
            {
                Logger.Log($"zip failed: {exZip.Message}");
            }

            Logger.Log("done.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FATAL: " + ex.Message);
            return 10;
        }
        finally
        {
            Logger.Log("shutting down logger");
            Logger.Close();
        }
    }

    static Dictionary<string, string> ParseOptions(IEnumerable<string> rest)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? pendingKey = null;
        foreach (var token in rest)
        {
            if (token.StartsWith("--"))
            {
                pendingKey = token;
                if (!dict.ContainsKey(pendingKey)) dict[pendingKey] = "true";
            }
            else if (pendingKey != null)
            {
                dict[pendingKey] = token;
                pendingKey = null;
            }
        }
        return dict;
    }

    static bool ParseBool(string? s, bool @default)
        => s == null ? @default
                     : s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                       s.Equals("1") || s.Equals("yes", StringComparison.OrdinalIgnoreCase);
}

class BodsDownloader
{
    private readonly string? _apiKey;
    private readonly bool _useQuery;
    private readonly bool _useHeader;
    private readonly HttpClient _http = new();

    public BodsDownloader(string? apiKey, bool useQuery, bool useHeader)
    {
        _apiKey = apiKey; _useQuery = useQuery; _useHeader = useHeader;
        _http.Timeout = TimeSpan.FromMinutes(5);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TxC2GTFS/1.8");
    }

    public async Task<List<string>> DownloadDatasetAsync(string datasetId, string workDir)
    {
        var baseUrl = $"https://data.bus-data.dft.gov.uk/timetable/dataset/{datasetId}/download/";
        var url = baseUrl;

        if (!string.IsNullOrWhiteSpace(_apiKey) && _useQuery)
        {
            var sep = url.Contains('?') ? "&" : "?";
            url = $"{url}{sep}api_key={Uri.EscapeDataString(_apiKey)}";
        }
        if (!string.IsNullOrWhiteSpace(_apiKey) && _useHeader)
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        Logger.Log($"GET {url} (auth: query={_useQuery && !string.IsNullOrWhiteSpace(_apiKey)}, header={_useHeader && !string.IsNullOrWhiteSpace(_apiKey)})");

        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!resp.IsSuccessStatusCode)
        {
            Console.Error.WriteLine($"ERROR: HTTP {(int)resp.StatusCode} from BODS. URL: {baseUrl}");
            Console.Error.WriteLine("Tip: Try toggling --query-auth/--header-auth or pass --api-key.");
            return new();
        }

        Logger.Log($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} | content-type={resp.Content.Headers.ContentType?.MediaType}");

        var contentType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
        var bufPath = Path.Combine(workDir, "download.bin");
        Logger.Log($"saving response to {bufPath}");
        await using (var fs = File.Create(bufPath)) await resp.Content.CopyToAsync(fs);

        var outList = new List<string>();
        if (contentType.Contains("zip") || Path.GetExtension(bufPath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            Logger.Log("detected ZIP payload; extracting …");
            var zipPath = Path.Combine(workDir, "dataset.zip");
            File.Move(bufPath, zipPath, true);
            var unzipDir = Path.Combine(workDir, "unzipped");
            System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, unzipDir, true);
            outList.AddRange(Directory.GetFiles(unzipDir, "*.xml", SearchOption.AllDirectories));
            Logger.Log($"unzipped; xml files found: {outList.Count}");
        }
        else
        {
            Logger.Log("single XML payload detected");
            var xmlPath = Path.Combine(workDir, "dataset.xml");
            File.Move(bufPath, xmlPath, true);
            outList.Add(xmlPath);
        }
        return outList;
    }
}

#region GTFS types

class GtfsFeed
{
    public List<GtfsAgency> Agencies { get; } = new();
    public List<GtfsRoute> Routes { get; } = new();
    public List<GtfsCalendar> Calendars { get; } = new();
    public List<GtfsCalendarDate> CalendarDates { get; } = new();
    public List<GtfsTrip> Trips { get; } = new();
    public List<GtfsStop> Stops { get; } = new();
    public List<GtfsStopTime> StopTimes { get; } = new();
    public List<GtfsShape> Shapes { get; } = new();
}

record GtfsAgency(string agency_id, string agency_name, string agency_url, string agency_timezone = "Europe/London");
record GtfsRoute(string route_id, string agency_id, string route_short_name, string route_long_name, int route_type = 3);
record GtfsCalendar(string service_id, int monday, int tuesday, int wednesday, int thursday, int friday, int saturday, int sunday, string start_date, string end_date);
record GtfsCalendarDate(string service_id, string date, int exception_type);
record GtfsTrip(string route_id, string service_id, string trip_id, string trip_headsign = "", string direction_id = "0", string shape_id = "");
record GtfsStop(string stop_id, string stop_name, double stop_lat, double stop_lon);
record GtfsStopTime(string trip_id, string arrival_time, string departure_time, string stop_id, int stop_sequence);
record GtfsShape(string shape_id, double shape_pt_lat, double shape_pt_lon, int shape_pt_sequence, double shape_dist_traveled);

#endregion

sealed class StringPairIgnoreCaseComparer : IEqualityComparer<(string, string)>
{
    public bool Equals((string, string) x, (string, string) y) =>
        string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase);
    public int GetHashCode((string, string) obj) =>
        (StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item1) * 397) ^
         StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item2);
}

// Minimal OSGB36 → WGS84 converter (no external deps)
static class OsGrid
{
    const double a = 6377563.396, b = 6356256.909, F0 = 0.9996012717;
    const double lat0 = 49 * Math.PI / 180.0, lon0 = -2 * Math.PI / 180.0;
    const double N0 = -100000.0, E0 = 400000.0;
    const double e2 = 1 - (b * b) / (a * a), n = (a - b) / (a + b);
    const double tx = 446.448, ty = -125.157, tz = 542.060;
    const double rx = 0.1502 * Math.PI / 648000.0, ry = 0.2470 * Math.PI / 648000.0, rz = 0.8421 * Math.PI / 648000.0;
    const double s1 = 1 + 20.4894e-6;

    public static (double lat, double lon) ENtoWgs84(double E, double N)
    {
        double phi = lat0, M = 0;
        do
        {
            phi = (N - N0 - M) / (a * F0) + phi;
            double Ma = (1 + n + (5.0 / 4.0) * n * n + (5.0 / 4.0) * n * n * n) * (phi - lat0);
            double Mb = (3 * n + 3 * n * n + (21.0 / 8.0) * n * n * n) * Math.Sin(phi - lat0) * Math.Cos(phi + lat0);
            double Mc = ((15.0 / 8.0) * n * n + (15.0 / 8.0) * n * n * n) * Math.Sin(2 * (phi - lat0)) * Math.Cos(2 * (phi + lat0));
            double Md = (35.0 / 24.0) * n * n * n * Math.Sin(3 * (phi - lat0)) * Math.Cos(3 * (phi + lat0));
            M = b * F0 * (Ma - Mb + Mc - Md);
        } while (Math.Abs(N - N0 - M) >= 1e-5);

        double v = a * F0 / Math.Sqrt(1 - e2 * Math.Sin(phi) * Math.Sin(phi));
        double rho = a * F0 * (1 - e2) / Math.Pow(1 - e2 * Math.Sin(phi) * Math.Sin(phi), 1.5);
        double eta2 = v / rho - 1;

        double VII = Math.Tan(phi) / (2 * rho * v);
        double VIII = Math.Tan(phi) / (24 * rho * Math.Pow(v, 3)) * (5 + 3 * Math.Tan(phi) * Math.Tan(phi) + eta2 - 9 * Math.Tan(phi) * Math.Tan(phi) * eta2);
        double IX = Math.Tan(phi) / (720 * rho * Math.Pow(v, 5)) * (61 + 90 * Math.Tan(phi) * Math.Tan(phi) + 45 * Math.Pow(Math.Tan(phi), 4));
        double X = 1 / (v * Math.Cos(phi));
        double XI = 1 / (6 * Math.Pow(v, 3) * Math.Cos(phi)) * (v / rho + 2 * Math.Tan(phi) * Math.Tan(phi));
        double XII = 1 / (120 * Math.Pow(v, 5) * Math.Cos(phi)) * (5 + 28 * Math.Tan(phi) * Math.Tan(phi) + 24 * Math.Pow(Math.Tan(phi), 4));
        double XIIA = 1 / (5040 * Math.Pow(v, 7) * Math.Cos(phi)) * (61 + 662 * Math.Tan(phi) * Math.Tan(phi) + 1320 * Math.Pow(Math.Tan(phi), 4) + 720 * Math.Pow(Math.Tan(phi), 6));

        double dE = (E - E0);
        double phiOSGB = phi - VII * dE * dE + VIII * Math.Pow(dE, 4) - IX * Math.Pow(dE, 6);
        double lamOSGB = lon0 + X * dE - XI * Math.Pow(dE, 3) + XII * Math.Pow(dE, 5) - XIIA * Math.Pow(dE, 7);

        (double x1, double y1, double z1) = LatLonToCartesian(phiOSGB, lamOSGB, a, b);
        double x2 = tx + s1 * (x1 + (-rz) * y1 + (ry) * z1);
        double y2 = ty + s1 * ((rz) * x1 + y1 + (-rx) * z1);
        double z2 = tz + s1 * ((-ry) * x1 + (rx) * y1 + z1);

        const double a84 = 6378137.0, b84 = 6356752.314245;
        var (phi84, lam84) = CartesianToLatLon(x2, y2, z2, a84, b84);
        return (phi84 * 180 / Math.PI, lam84 * 180 / Math.PI);
    }
    static (double x, double y, double z) LatLonToCartesian(double phi, double lam, double A, double B)
    {
        double e2loc = 1 - (B * B) / (A * A);
        double v = A / Math.Sqrt(1 - e2loc * Math.Sin(phi) * Math.Sin(phi));
        return (v * Math.Cos(phi) * Math.Cos(lam), v * Math.Cos(phi) * Math.Sin(lam), (v * (1 - e2loc)) * Math.Sin(phi));
    }
    static (double phi, double lam) CartesianToLatLon(double x, double y, double z, double A, double B)
    {
        double e2loc = 1 - (B * B) / (A * A);
        double p = Math.Sqrt(x * x + y * y);
        double phi = Math.Atan2(z, p * (1 - e2loc));
        double phiPrev;
        do
        {
            phiPrev = phi;
            double v = A / Math.Sqrt(1 - e2loc * Math.Sin(phi) * Math.Sin(phi));
            phi = Math.Atan2(z + e2loc * v * Math.Sin(phi), p);
        } while (Math.Abs(phi - phiPrev) > 1e-12);
        return (phi, Math.Atan2(y, x));
    }
}

class TxcToGtfsConverter
{
    // stop maps
    private readonly Dictionary<string, GtfsStop> _stopsByAtco = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _jpStopToAtco = new(StringComparer.OrdinalIgnoreCase); // JourneyPatternStopPointRef -> StopPointRef
    private readonly HashSet<string> _emittedShapeIds = new(StringComparer.OrdinalIgnoreCase);

    // geometry maps
    private readonly Dictionary<(string From, string To), List<(double lat, double lon)>> _routeLinkGeomPair =
        new(new StringPairIgnoreCaseComparer());
    private readonly Dictionary<string, List<(double lat, double lon)>> _routeLinkGeomById =
        new(StringComparer.OrdinalIgnoreCase);

    // JPTL index by id (for VJ overrides)
    private readonly Dictionary<string, (string? fromRef, string? toRef, string? routeLinkRef)> _jptlById =
        new(StringComparer.OrdinalIgnoreCase);

    public GtfsFeed Convert(IEnumerable<string> txcXmlPaths, string? debugSummaryOut = null, string? missingStopCoordsOut = null)
    {
        var gtfs = new GtfsFeed();
        var agencyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var serviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int cServices = 0, cJp = 0, cJpSec = 0, cVj = 0, cVjLinked = 0;
        var missingCoord = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var swAll = System.Diagnostics.Stopwatch.StartNew();
        Logger.Log("converter: begin");

        int fileIndex = 0, backfilled = 0;
        var totalFiles = txcXmlPaths.Count();
        foreach (var path in txcXmlPaths)
        {
            fileIndex++;
            var swFile = System.Diagnostics.Stopwatch.StartNew();
            Logger.Log($"[{fileIndex}/{totalFiles}] loading XML: {Path.GetFileName(path)}");

            try
            {
                XDocument doc;
                try { doc = XDocument.Load(path, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo); }
                catch (Exception ex) { Console.Error.WriteLine($"WARN: Failed to load XML {Path.GetFileName(path)}: {ex.Message}"); continue; }

                var txc = doc.Root;
                if (txc == null) { Console.Error.WriteLine($"WARN: No root in {path}"); continue; }

                Logger.Log($"[{fileIndex}/{totalFiles}] xml loaded; root: {txc?.Name.LocalName ?? "null"}");


                // Agencies (Operators)
                foreach (var op in E(F(txc, "Operators") ?? new XElement("nil"), "Operator"))
                {
                    var opId = V(op, "OperatorCode") ?? V(op, "OperatorShortName") ?? "OP";
                    var opName = V(op, "OperatorShortName") ?? V(op, "OperatorName") ?? opId;
                    var agencyId = SafeId(opId);
                    if (agencyIds.Add(agencyId))
                        gtfs.Agencies.Add(new GtfsAgency(agencyId, opName, "https://data.bus-data.dft.gov.uk/"));
                }
                if (gtfs.Agencies.Count == 0)
                    gtfs.Agencies.Add(new GtfsAgency("AGENCY", "Unknown Operator", "https://data.bus-data.dft.gov.uk/"));

                Logger.Log($"[{fileIndex}/{totalFiles}] operators/agency count: {gtfs.Agencies.Count}");

                // Stops (StopPoints)
                var stopsRoot = F(txc, "StopPoints");
                if (stopsRoot != null)
                {
                    // NOTE: Many feeds put AnnotatedStopPointRef in a separate top-level element.
                    // We still keep this loop in case a feed nests them under StopPoints.
                    foreach (var a in E(stopsRoot, "AnnotatedStopPointRef"))
                    {
                        var atco = V(a, "StopPointRef");
                        if (string.IsNullOrWhiteSpace(atco)) continue;
                        var name = V(a, "CommonName") ?? atco;
                        var loc = F(a, "Location");
                        var latStr = V(loc, "Latitude");
                        var lonStr = V(loc, "Longitude");

                        // *** CHANGE: also accept Easting/Northing when lat/lon missing
                        var eStr = V(loc, "Easting");
                        var nStr = V(loc, "Northing");

                        double lat = 0, lon = 0;
                        var hasLatLon =
                            double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out lat) &
                            double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out lon);

                        if (!hasLatLon && double.TryParse(eStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) &&
                                         double.TryParse(nStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                        {
                            (lat, lon) = OsGrid.ENtoWgs84(e, n);
                            hasLatLon = true;
                        }

                        if (!_stopsByAtco.ContainsKey(atco))
                        {
                            var s = new GtfsStop(atco, name, hasLatLon ? lat : 0, hasLatLon ? lon : 0);
                            if (!hasLatLon) missingCoord.Add(atco);
                            _stopsByAtco[atco] = s;
                            gtfs.Stops.Add(s);
                        }
                    }

                    foreach (var st in E(stopsRoot, "StopPoint"))
                    {
                        var atco = V(st, "AtcoCode");
                        if (string.IsNullOrWhiteSpace(atco)) continue;
                        var name = V(F(st, "Descriptor"), "CommonName") ?? atco;
                        var loc = F(F(st, "Place"), "Location");
                        var latStr = V(loc, "Latitude");
                        var lonStr = V(loc, "Longitude");

                        // *** CHANGE: accept Easting/Northing for StopPoint too
                        var eStr = V(loc, "Easting");
                        var nStr = V(loc, "Northing");

                        double lat = 0, lon = 0;
                        var hasLatLon =
                            double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out lat) &
                            double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out lon);

                        if (!hasLatLon && double.TryParse(eStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) &&
                                         double.TryParse(nStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                        {
                            (lat, lon) = OsGrid.ENtoWgs84(e, n);
                            hasLatLon = true;
                        }

                        if (!_stopsByAtco.ContainsKey(atco))
                        {
                            var s = new GtfsStop(atco, name, hasLatLon ? lat : 0, hasLatLon ? lon : 0);
                            if (!hasLatLon) missingCoord.Add(atco);
                            _stopsByAtco[atco] = s;
                            gtfs.Stops.Add(s);
                        }
                    }
                }

                // *** CHANGE: Also read top-level AnnotatedStopPoints (common in many feeds)
                var annRoot = F(txc, "AnnotatedStopPoints");
                if (annRoot != null)
                {
                    foreach (var a in E(annRoot, "AnnotatedStopPointRef"))
                    {
                        var atco = V(a, "StopPointRef");
                        if (string.IsNullOrWhiteSpace(atco)) continue;
                        var name = V(a, "CommonName") ?? atco;
                        var loc = F(a, "Location");
                        var latStr = V(loc, "Latitude");
                        var lonStr = V(loc, "Longitude");
                        var eStr = V(loc, "Easting");
                        var nStr = V(loc, "Northing");

                        double lat = 0, lon = 0;
                        var hasLatLon =
                            double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out lat) &
                            double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out lon);

                        if (!hasLatLon && double.TryParse(eStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) &&
                                         double.TryParse(nStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                        {
                            (lat, lon) = OsGrid.ENtoWgs84(e, n);
                            hasLatLon = true;
                        }

                        if (!_stopsByAtco.ContainsKey(atco))
                        {
                            var s = new GtfsStop(atco, name, hasLatLon ? lat : 0, hasLatLon ? lon : 0);
                            if (!hasLatLon) missingCoord.Add(atco);
                            _stopsByAtco[atco] = s;
                            gtfs.Stops.Add(s);
                        }
                    }
                }

                // JourneyPatternStopPoints → map JPStopPointRef → StopPointRef (ATCO)
                foreach (var jpsps in txc.Descendants().Where(d => d.Name.LocalName == "JourneyPatternStopPoints"))
                {
                    foreach (var jp in jpsps.Elements().Where(e => e.Name.LocalName == "JourneyPatternStopPoint"))
                    {
                        var jpId = jp.Attribute("id")?.Value ?? V(jp, "JourneyPatternStopPointId") ?? V(jp, "JourneyPatternStopPointRef");
                        var stopRef = V(jp, "StopPointRef"); // this should be ATCO or local StopPoint id
                        if (!string.IsNullOrWhiteSpace(jpId) && !string.IsNullOrWhiteSpace(stopRef))
                            _jpStopToAtco[jpId!] = stopRef!;
                    }
                }

                Logger.Log($"[{fileIndex}/{totalFiles}] JPStopPointRef→StopPointRef mappings: {_jpStopToAtco.Count}");

                // Build geometry (RouteLink Mapping + fallback) AND index JourneyPatternTimingLink by id
                BuildRouteLinkGeometryAndIndexJptl(txc);

                // *** CHANGE: pass gtfs so we can update the list as well as the dictionary
                backfilled += BackfillStopCoordsFromGeometry(gtfs);

                Logger.Log($"[{fileIndex}/{totalFiles}] stops so far: {gtfs.Stops.Count}, backfilled stops so far: {backfilled}");

                // Services
                var servicesElm = F(txc, "Services");
                var services = servicesElm != null ? E(servicesElm, "Service") : Enumerable.Empty<XElement>();
                var (startDate, endDate) = ExtractGlobalOperatingPeriod(txc);

                var allVJ = F(txc, "VehicleJourneys") != null
                            ? E(F(txc, "VehicleJourneys")!, "VehicleJourney")
                            : Enumerable.Empty<XElement>();
                cVj += allVJ.Count();

                Logger.Log($"[{fileIndex}/{totalFiles}] services found: {services.Count()} | VJs in file: {allVJ.Count()}");

                foreach (var svc in services)
                {
                    var routeLabel = V(F(F(svc, "Lines"), "Line"), "LineName")
                        ?? V(F(svc, "RegisteredLocalBusService"), "ServiceNumber")
                        ?? "Route";
                    Logger.Log($"[{fileIndex}/{totalFiles}] service: {routeLabel}");

                    cServices++;
                    var lineName = V(F(F(svc, "Lines"), "Line"), "LineName")
                                ?? V(F(svc, "RegisteredLocalBusService"), "ServiceNumber")
                                ?? "Route";
                    var routeId = SafeId(lineName);
                    var agencyId = gtfs.Agencies.First().agency_id;

                    if (routeIds.Add(routeId))
                        gtfs.Routes.Add(new GtfsRoute(routeId, agency_id: agencyId, route_short_name: lineName, route_long_name: V(svc, "Description") ?? lineName, route_type: 3));

                    var serviceId = $"{routeId}_SVC";
                    if (serviceIds.Add(serviceId))
                        gtfs.Calendars.Add(new GtfsCalendar(serviceId, 1, 1, 1, 1, 1, 1, 1, startDate, endDate));

                    // JourneyPatterns under this service
                    var jpElems = (F(F(svc, "StandardService"), "JourneyPatterns") != null
                                  ? E(F(F(svc, "StandardService"), "JourneyPatterns")!, "JourneyPattern")
                                  : E(F(svc, "StandardService") ?? new XElement("nil"), "JourneyPattern")).ToList();

                    var jps = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
                    foreach (var jp in jpElems)
                    {
                        cJp++;
                        var keys = new[]{
                            jp.Attribute("id")?.Value,
                            V(jp,"JourneyPatternId"),
                            V(jp,"PrivateCode"),
                            V(jp,"Description")
                        };
                        foreach (var key in keys.Where(s => !string.IsNullOrWhiteSpace(s)))
                            if (!jps.ContainsKey(key!)) jps[key!] = jp;
                    }

                    // VehicleJourneys for this service
                    var serviceKeys = new List<string?> {
                        svc.Attribute("id")?.Value,
                        V(svc,"ServiceCode"),
                        V(svc,"PrivateCode"),
                        V(F(svc,"RegisteredLocalBusService"),"ServiceNumber"),
                        lineName
                    }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                    var vjsForService = allVJ.Where(vj =>
                    {
                        var srefElm = F(vj, "ServiceRef");
                        var sref = srefElm?.Attribute("ref")?.Value ?? srefElm?.Value;
                        return string.IsNullOrWhiteSpace(sref) || serviceKeys.Contains(sref!, StringComparer.OrdinalIgnoreCase);
                    });

                    int vjCounter = 0;
                    int vjTotal = vjsForService.Count();
                    Logger.Log($"[{fileIndex}/{totalFiles}] processing {vjTotal} VehicleJourneys for service {routeLabel}");

                    foreach (var vj in vjsForService)
                    {
                        vjCounter++;
                        if (vjCounter % 500 == 0 || vjCounter == vjTotal)
                            Logger.Log($"[{fileIndex}/{totalFiles}] … VJ {vjCounter}/{vjTotal}");

                        var tripId = V(vj, "VehicleJourneyCode") ?? V(vj, "PrivateCode") ?? Guid.NewGuid().ToString("N");

                        var jpRefElm = F(vj, "JourneyPatternRef");
                        var jpRef = jpRefElm?.Attribute("ref")?.Value ?? jpRefElm?.Value;
                        // NOTE: journey patterns looked up below once 'jps' is populated (unchanged)

                        var legs = BuildLegsFromVjOverrides(vj);
                        if (legs.Count == 0)
                        {
                            var sectionRefs = E(jpElems.FirstOrDefault(), "JourneyPatternSectionRefs").SelectMany(r => E(r, "JourneyPatternSectionRef"))
                                                .Select(x => x.Attribute("ref")?.Value ?? x.Value).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
                            if (sectionRefs.Count == 0)
                                sectionRefs = E(jpElems.FirstOrDefault() ?? new XElement("nil"), "JourneyPatternSectionRef").Select(x => x.Attribute("ref")?.Value ?? x.Value).ToList();

                            foreach (var sec in AllJourneyPatternSectionsFor(jpElems.FirstOrDefault() ?? new XElement("nil")))
                                legs.AddRange(BuildLegsFromSection(sec));

                            if (sectionRefs.Count > 0)
                            {
                                var byId = legs.GroupBy(l => l.SectionId ?? "").ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
                                legs = new();
                                foreach (var sr in sectionRefs)
                                    if (byId.TryGetValue(sr, out var list)) legs.AddRange(list);
                            }
                        }

                        if (legs.Count == 0)
                        {
                            Console.Error.WriteLine($"WARN: No timing legs derived for trip {tripId}");
                            continue;
                        }

                        Logger.Log($"[{fileIndex}/{totalFiles}] trip {tripId}: legs={legs.Count}");

                        var departureTimeStr = V(vj, "DepartureTime") ?? "00:00:00";
                        var direction = "0"; // unchanged
                        var headsign = "";

                        var t = ParseHms(departureTimeStr);
                        int seq = 1;

                        var firstFrom = ResolveStopId(legs.First().FromStop);
                        if (!string.IsNullOrWhiteSpace(firstFrom))
                            AddStopTime(gtfs, tripId, firstFrom!, t, t, seq++);

                        var tripGeom = new List<(double lat, double lon)>();
                        var tripStopsSoFar = new List<string>();
                        if (!string.IsNullOrWhiteSpace(firstFrom)) tripStopsSoFar.Add(firstFrom!);

                        foreach (var leg in legs)
                        {
                            var run = leg.RunTime == TimeSpan.Zero ? TimeSpan.FromSeconds(60) : leg.RunTime;
                            t = t.Add(run);

                            var toStopId = ResolveStopId(leg.ToStop);

                            if (string.IsNullOrWhiteSpace(toStopId) && !string.IsNullOrWhiteSpace(leg.RouteLinkRef) &&
                                _routeLinkGeomById.TryGetValue(leg.RouteLinkRef!, out var rpts) && rpts.Count > 0)
                            {
                                toStopId = $"RL_{leg.RouteLinkRef}_B";
                                EnsureStop(gtfs, toStopId!, rpts.Last().lat, rpts.Last().lon);
                            }

                            if (!string.IsNullOrWhiteSpace(toStopId))
                            {
                                AddStopTime(gtfs, tripId, toStopId!, t, t, seq++);
                                tripStopsSoFar.Add(toStopId!);
                            }

                            var poly = ResolveGeometryForLeg(leg, tripStopsSoFar);
                            if (poly.Count == 0 && !string.IsNullOrWhiteSpace(leg.RouteLinkRef))
                                _routeLinkGeomById.TryGetValue(leg.RouteLinkRef!, out poly);
                            if (poly.Count == 0)
                            {
                                var p = StopCoords(ResolveStopId(leg.FromStop));
                                var q = StopCoords(toStopId);
                                if (p.HasValue && q.HasValue) poly = new() { p.Value, q.Value };
                            }
                            tripGeom.AddRange(AppendWithoutDuplicate(tripGeom, poly));
                        }

                        var shapeId = ComputeShapeId(routeId, tripGeom);
                        gtfs.Trips.Add(new GtfsTrip(routeId, serviceId, tripId, headsign, direction, shapeId));

                        if (_emittedShapeIds.Add(shapeId))
                        {
                            double dist = 0; int sseq = 1; (double lat, double lon)? prev = null;
                            foreach (var (lat, lon) in tripGeom)
                            {
                                if (prev.HasValue) dist += HaversineKm(prev.Value.lat, prev.Value.lon, lat, lon);
                                gtfs.Shapes.Add(new GtfsShape(shapeId, lat, lon, sseq++, dist * 1000.0));
                                prev = (lat, lon);
                            }
                        }

                        Logger.Log($"[{fileIndex}/{totalFiles}] trip {tripId}: shapes points added={gtfs.Shapes.Count}");

                        cVjLinked++;
                    }
                }
            }
            catch (Exception exFile)
            {
                Logger.Log($"[{fileIndex}/{totalFiles}] ERROR while processing {Path.GetFileName(path)}: {exFile.Message}");
                continue;
            }
            finally
            {
                swFile.Stop();
                Logger.Log($"[{fileIndex}/{totalFiles}] finished {Path.GetFileName(path)} in {swFile.Elapsed.TotalSeconds:0.0}s");
            }
        }

        // ensure every stop_id referenced in stop_times exists
        var known = new HashSet<string>(gtfs.Stops.Select(s => s.stop_id), StringComparer.OrdinalIgnoreCase);
        foreach (var sid in gtfs.StopTimes.Select(st => st.stop_id).Distinct())
            if (!known.Contains(sid)) gtfs.Stops.Add(new GtfsStop(sid, sid, 0, 0));

        if (!string.IsNullOrWhiteSpace(debugSummaryOut))
        {
            File.WriteAllText(debugSummaryOut,
                $"Stops: {gtfs.Stops.Count}\r\nTrips: {gtfs.Trips.Count}\r\nStopTimes: {gtfs.StopTimes.Count}\r\nShapes pts: {gtfs.Shapes.Count}\r\n");
            Console.WriteLine($"Wrote parse summary: {debugSummaryOut}");
        }

        if (!string.IsNullOrWhiteSpace(missingStopCoordsOut) && missingCoord.Count > 0)
        {
            using var sw = new StreamWriter(missingStopCoordsOut, false, new UTF8Encoding(false));
            sw.WriteLine("stop_id,stop_name,stop_lat,stop_lon");
            foreach (var id in missingCoord.OrderBy(x => x))
            {
                var s = _stopsByAtco[id];
                sw.WriteLine($"{s.stop_id},{s.stop_name},{s.stop_lat.ToString(CultureInfo.InvariantCulture)},{s.stop_lon.ToString(CultureInfo.InvariantCulture)}");
            }
            Console.WriteLine($"Wrote {missingStopCoordsOut}");
        }

        swAll.Stop();
        Logger.Log($"converter: end | totals -> stops={gtfs.Stops.Count}, trips={gtfs.Trips.Count}, stop_times={gtfs.StopTimes.Count}, shape_pts={gtfs.Shapes.Count}, elapsed={swAll.Elapsed:hh\\:mm\\:ss}");

        return gtfs;
    }

    // ===== XML helpers (namespace-agnostic)
    static IEnumerable<XElement> E(XElement p, string name) => p.Elements().Where(x => x.Name.LocalName == name);
    static XElement? F(XElement? p, string name) => p?.Elements().FirstOrDefault(x => x.Name.LocalName == name);
    static string? V(XElement? p, string name) => p?.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value;

    private string? ResolveStopId(string? refId)
    {
        if (string.IsNullOrWhiteSpace(refId)) return null;
        if (_jpStopToAtco.TryGetValue(refId!, out var atco)) return atco;
        return refId;
    }

    private void BuildRouteLinkGeometryAndIndexJptl(XElement txc)
    {
        int jptlIndexed = 0;
        int routeLinks = 0;
        int mappedLinks = 0;

        foreach (var jps in txc.Descendants().Where(d => d.Name.LocalName == "JourneyPatternSection"))
        {
            var secId = V(jps, "JourneyPatternSectionId") ?? jps.Attribute("id")?.Value;
            foreach (var tl in jps.Elements().Where(e => e.Name.LocalName == "JourneyPatternTimingLink"))
            {
                var id = tl.Attribute("id")?.Value ?? V(tl, "JourneyPatternTimingLinkId");
                var fromRef = V(F(tl, "From"), "StopPointRef") ?? V(F(tl, "From"), "JourneyPatternStopPointRef") ?? AnyRef(F(tl, "From"));
                var toRef = V(F(tl, "To"), "StopPointRef") ?? V(F(tl, "To"), "JourneyPatternStopPointRef") ?? AnyRef(F(tl, "To"));
                var rlrElm = F(tl, "RouteLinkRef");
                var rlid = rlrElm?.Attribute("ref")?.Value ?? rlrElm?.Value;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    _jptlById[id!] = (fromRef, toRef, rlid);
                    jptlIndexed++;
                }
            }
        }

        var routeSections = txc.Descendants().Where(x => x.Name.LocalName == "RouteSection");
        foreach (var sec in routeSections)
            foreach (var rl in sec.Elements().Where(e => e.Name.LocalName == "RouteLink"))
            {
                var rlid = V(rl, "RouteLinkId") ?? rl.Attribute("id")?.Value;
                var fromRef = V(F(rl, "From"), "StopPointRef") ?? V(F(rl, "From"), "RoutePointRef");
                var toRef = V(F(rl, "To"), "StopPointRef") ?? V(F(rl, "To"), "RoutePointRef");

                var mapping = F(F(rl, "Track") ?? new XElement("nil"), "Mapping");
                var points = new List<(double lat, double lon)>();

                if (mapping != null)
                {
                    foreach (var loc in E(mapping, "Location"))
                    {
                        var latStr = V(loc, "Latitude");
                        var lonStr = V(loc, "Longitude");
                        var eStr = V(loc, "Easting");
                        var nStr = V(loc, "Northing");

                        if (!string.IsNullOrWhiteSpace(latStr) && !string.IsNullOrWhiteSpace(lonStr) &&
                            double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
                            double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
                        {
                            points.Add((lat, lon));
                        }
                        else if (!string.IsNullOrWhiteSpace(eStr) && !string.IsNullOrWhiteSpace(nStr) &&
                                 double.TryParse(eStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var e) &&
                                 double.TryParse(nStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                        {
                            points.Add(OsGrid.ENtoWgs84(e, n));
                            routeLinks++;
                            if (points.Count > 1) mappedLinks++;
                        }
                    }
                }

                if (points.Count == 0 && !string.IsNullOrWhiteSpace(fromRef) && !string.IsNullOrWhiteSpace(toRef))
                {
                    var p = StopCoords(ResolveStopId(fromRef));
                    var q = StopCoords(ResolveStopId(toRef));
                    if (p.HasValue && q.HasValue)
                    {
                        points = new List<(double, double)> { p.Value, q.Value };
                        routeLinks++;
                        if (points.Count > 1) mappedLinks++;
                    }
                }

                if (points.Count > 1)
                {
                    if (!string.IsNullOrWhiteSpace(fromRef) && !string.IsNullOrWhiteSpace(toRef))
                    {
                        var kf = ResolveStopId(fromRef) ?? fromRef!;
                        var kt = ResolveStopId(toRef) ?? toRef!;
                        _routeLinkGeomPair[(kf, kt)] = points;
                        var rev = new List<(double, double)>(points); rev.Reverse();
                        _routeLinkGeomPair[(kt, kf)] = rev;
                    }
                    if (!string.IsNullOrWhiteSpace(rlid))
                        _routeLinkGeomById[rlid!] = points;
                }
            }

        Logger.Log($"geometry/index: JPTL indexed={jptlIndexed}, RouteLinks seen={routeLinks}, RouteLinks with geometry={mappedLinks}, pairKeys={_routeLinkGeomPair.Count}, rlidKeys={_routeLinkGeomById.Count}");
    }

    /* ---------- Back-fill stop coords from first/last mapping point ---------- */
    // *** CHANGE: accept 'gtfs' so we update the emitted list as well as the dictionary
    private int BackfillStopCoordsFromGeometry(GtfsFeed gtfs)
    {
        int updated = 0;
        foreach (var kv in _routeLinkGeomPair)
        {
            var from = ResolveStopId(kv.Key.From);
            var to = ResolveStopId(kv.Key.To);
            var pts = kv.Value;
            if (pts.Count == 0) continue;

            if (!string.IsNullOrWhiteSpace(from) && _stopsByAtco.TryGetValue(from!, out var sFrom))
            {
                if (AlmostZero(sFrom.stop_lat) && AlmostZero(sFrom.stop_lon))
                {
                    var p = pts[0];
                    var ns = new GtfsStop(sFrom.stop_id, sFrom.stop_name, p.lat, p.lon);
                    _stopsByAtco[from!] = ns;
                    // *** CHANGE: replace in gtfs.Stops too
                    for (int i = 0; i < gtfs.Stops.Count; i++)
                        if (string.Equals(gtfs.Stops[i].stop_id, ns.stop_id, StringComparison.OrdinalIgnoreCase))
                            gtfs.Stops[i] = ns;
                    updated++;
                }
            }
            if (!string.IsNullOrWhiteSpace(to) && _stopsByAtco.TryGetValue(to!, out var sTo))
            {
                if (AlmostZero(sTo.stop_lat) && AlmostZero(sTo.stop_lon))
                {
                    var q = pts[^1];
                    var ns = new GtfsStop(sTo.stop_id, sTo.stop_name, q.lat, q.lon);
                    _stopsByAtco[to!] = ns;
                    // *** CHANGE: replace in gtfs.Stops too
                    for (int i = 0; i < gtfs.Stops.Count; i++)
                        if (string.Equals(gtfs.Stops[i].stop_id, ns.stop_id, StringComparison.OrdinalIgnoreCase))
                            gtfs.Stops[i] = ns;
                    updated++;
                }
            }
        }
        return updated;
    }

    private static bool AlmostZero(double v) => Math.Abs(v) < 1e-9;

    private static string? AnyRef(XElement? p)
        => p?.Elements().FirstOrDefault(x => x.Name.LocalName.EndsWith("Ref"))?.Attribute("ref")?.Value
        ?? p?.Elements().FirstOrDefault(x => x.Name.LocalName.EndsWith("Ref"))?.Value;

    private List<Leg> BuildLegsFromVjOverrides(XElement vj)
    {
        var legs = new List<Leg>();
        var vjTls = F(vj, "VehicleJourneyTimingLinks");
        if (vjTls == null) return legs;

        foreach (var tl in E(vjTls, "VehicleJourneyTimingLink"))
        {
            var jptlRefElm = F(tl, "JourneyPatternTimingLinkRef");
            var jptlId = jptlRefElm?.Attribute("ref")?.Value ?? jptlRefElm?.Value;
            string? from = null, to = null, rlid = null;

            if (!string.IsNullOrWhiteSpace(jptlId) && _jptlById.TryGetValue(jptlId!, out var baseLink))
            { from = baseLink.fromRef; to = baseLink.toRef; rlid = baseLink.routeLinkRef; }
            else
            {
                from = V(F(tl, "From"), "StopPointRef") ?? V(F(tl, "From"), "JourneyPatternStopPointRef") ?? AnyRef(F(tl, "From"));
                to = V(F(tl, "To"), "StopPointRef") ?? V(F(tl, "To"), "JourneyPatternStopPointRef") ?? AnyRef(F(tl, "To"));
            }

            var run = ParseDurationOrDefault(V(tl, "RunTime"), TimeSpan.Zero);
            if (run == TimeSpan.Zero) run = TimeSpan.FromSeconds(60);

            legs.Add(new Leg(null, from, to, run, rlid));
        }
        return legs;
    }

    private IEnumerable<XElement> AllJourneyPatternSectionsFor(XElement journeyPattern)
    {
        foreach (var s in E(F(journeyPattern, "JourneyPatternSections") ?? new XElement("nil"), "JourneyPatternSection"))
            yield return s;

        foreach (var s in journeyPattern.Document!.Root!.Descendants().Where(d => d.Name.LocalName == "JourneyPatternSection"))
            yield return s;
    }

    private List<Leg> BuildLegsFromSection(XElement sec)
    {
        var secId = V(sec, "JourneyPatternSectionId") ?? sec.Attribute("id")?.Value;
        var legs = new List<Leg>();
        foreach (var link in E(sec, "JourneyPatternTimingLink"))
        {
            string? from = V(F(link, "From"), "StopPointRef") ?? V(F(link, "From"), "JourneyPatternStopPointRef") ?? AnyRef(F(link, "From"));
            string? to = V(F(link, "To"), "StopPointRef") ?? V(F(link, "To"), "JourneyPatternStopPointRef") ?? AnyRef(F(link, "To"));
            var run = ParseDurationOrDefault(V(link, "RunTime"), TimeSpan.Zero);
            var rlrElm = F(link, "RouteLinkRef");
            var rlid = rlrElm?.Attribute("ref")?.Value ?? rlrElm?.Value;

            legs.Add(new Leg(secId, from, to, run, rlid));
        }
        return legs;
    }

    private List<(double lat, double lon)> ResolveGeometryForLeg(Leg leg, List<string> tripStopIdsSoFar)
    {
        var fromId = ResolveStopId(leg.FromStop);
        var toId = ResolveStopId(leg.ToStop);

        if (!string.IsNullOrWhiteSpace(fromId) && !string.IsNullOrWhiteSpace(toId))
        {
            var key = (fromId!, toId!);
            if (_routeLinkGeomPair.TryGetValue(key, out var pts)) return pts;
        }
        if (tripStopIdsSoFar.Count > 0 && !string.IsNullOrWhiteSpace(toId))
        {
            var prev = tripStopIdsSoFar[^1];
            if (_routeLinkGeomPair.TryGetValue((prev, toId!), out var pts2)) return pts2;
        }
        return new();
    }

    private void EnsureStop(GtfsFeed gtfs, string stopId, double lat, double lon)
    {
        if (!_stopsByAtco.ContainsKey(stopId))
        {
            var stop = new GtfsStop(stopId, stopId, lat, lon);
            _stopsByAtco[stopId] = stop;
            gtfs.Stops.Add(stop);
        }
    }

    private void AddStopTime(GtfsFeed gtfs, string tripId, string stopRef, TimeSpan arr, TimeSpan dep, int seq)
    {
        string Fmt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
        gtfs.StopTimes.Add(new GtfsStopTime(trip_id: tripId, arrival_time: Fmt(arr),
                                            departure_time: Fmt(dep), stop_id: stopRef, stop_sequence: seq));
    }

    private static string SafeId(string raw)
        => string.Join("_", raw.Split(Path.GetInvalidFileNameChars().Concat(new[] { ' ', '/', '\\' }).ToArray(),
                                      StringSplitOptions.RemoveEmptyEntries));

    private static (string start, string end) ExtractGlobalOperatingPeriod(XElement txc)
    {
        var start = DateTime.Today; var end = start.AddYears(1);
        var ops = txc.Descendants().FirstOrDefault(x => x.Name.LocalName == "OperatingPeriod");
        if (ops != null)
        {
            if (DateTime.TryParse(ops.Elements().FirstOrDefault(x => x.Name.LocalName == "StartDate")?.Value, out var s)) start = s;
            if (DateTime.TryParse(ops.Elements().FirstOrDefault(x => x.Name.LocalName == "EndDate")?.Value, out var e)) end = e;
        }
        return (start.ToString("yyyyMMdd"), end.ToString("yyyyMMdd"));
    }

    private static TimeSpan ParseHms(string hms)
        => TimeSpan.TryParse(hms, CultureInfo.InvariantCulture, out var ts) ? ts : TimeSpan.Zero;

    private static TimeSpan ParseDurationOrDefault(string? iso8601, TimeSpan def)
    {
        if (string.IsNullOrWhiteSpace(iso8601)) return def;
        try { return System.Xml.XmlConvert.ToTimeSpan(iso8601); } catch { return def; }
    }

    private (double lat, double lon)? StopCoords(string? stopId)
    {
        if (string.IsNullOrWhiteSpace(stopId)) return null;
        var sid = ResolveStopId(stopId);
        if (sid != null && _stopsByAtco.TryGetValue(sid, out var s))
            if (s.stop_lat != 0 || s.stop_lon != 0) return (s.stop_lat, s.stop_lon);
        return null;
    }

    private static IEnumerable<(double, double)> AppendWithoutDuplicate(List<(double, double)> current, List<(double, double)> addition)
    {
        if (addition.Count == 0) yield break;
        if (current.Count == 0) { foreach (var p in addition) yield return p; yield break; }
        var last = current[^1];
        foreach (var p in addition)
        {
            if (!(Math.Abs(p.Item1 - last.Item1) < 1e-8 && Math.Abs(p.Item2 - last.Item2) < 1e-8)) yield return p;
            last = p;
        }
    }

    private static string ComputeShapeId(string routeId, List<(double lat, double lon)> pts)
    {
        using var sha = SHA1.Create();
        var sb = new StringBuilder();
        foreach (var (lat, lon) in pts) sb.Append(lat.ToString("R", CultureInfo.InvariantCulture)).Append(',').Append(lon.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        var hex = System.Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
        return $"{routeId}_{hex.Substring(0, 12)}";
    }

    private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0088;
        double dLat = ToRad(lat2 - lat1), dLon = ToRad(lon2 - lon1);
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
    private static double ToRad(double deg) => deg * Math.PI / 180.0;

    record Leg(string? SectionId, string? FromStop, string? ToStop, TimeSpan RunTime, string? RouteLinkRef);
}

class GtfsWriter
{
    private readonly string _dir;
    public GtfsWriter(string outputDir) { _dir = outputDir; }

    public void Write(GtfsFeed feed)
    {
        WriteCsv("agency.txt", new[] { "agency_id,agency_name,agency_url,agency_timezone" },
            feed.Agencies.Select(a => $"{Csv(a.agency_id)},{Csv(a.agency_name)},{Csv(a.agency_url)},{Csv(a.agency_timezone)}"));

        WriteCsv("routes.txt", new[] { "route_id,agency_id,route_short_name,route_long_name,route_type" },
            feed.Routes.Select(r => $"{Csv(r.route_id)},{Csv(r.agency_id)},{Csv(r.route_short_name)},{Csv(r.route_long_name)},{r.route_type}"));

        WriteCsv("calendar.txt", new[] { "service_id,monday,tuesday,wednesday,thursday,friday,saturday,sunday,start_date,end_date" },
            feed.Calendars.Select(c => $"{Csv(c.service_id)},{c.monday},{c.tuesday},{c.wednesday},{c.thursday},{c.friday},{c.saturday},{c.sunday},{c.start_date},{c.end_date}"));

        if (feed.CalendarDates.Count > 0)
            WriteCsv("calendar_dates.txt", new[] { "service_id,date,exception_type" },
                feed.CalendarDates.Select(cd => $"{Csv(cd.service_id)},{cd.date},{cd.exception_type}"));

        WriteCsv("trips.txt", new[] { "route_id,service_id,trip_id,trip_headsign,direction_id,shape_id" },
            feed.Trips.Select(t => $"{Csv(t.route_id)},{Csv(t.service_id)},{Csv(t.trip_id)},{Csv(t.trip_headsign)},{Csv(t.direction_id)},{Csv(t.shape_id)}"));

        WriteCsv("stops.txt", new[] { "stop_id,stop_name,stop_lat,stop_lon" },
            feed.Stops.Select(s => $"{Csv(s.stop_id)},{Csv(s.stop_name)},{s.stop_lat.ToString(CultureInfo.InvariantCulture)},{s.stop_lon.ToString(CultureInfo.InvariantCulture)}"));

        WriteCsv("stop_times.txt", new[] { "trip_id,arrival_time,departure_time,stop_id,stop_sequence" },
            feed.StopTimes.OrderBy(st => st.trip_id).ThenBy(st => st.stop_sequence)
                .Select(st => $"{Csv(st.trip_id)},{st.arrival_time},{st.departure_time},{Csv(st.stop_id)},{st.stop_sequence}"));

        if (feed.Shapes.Count > 0)
            WriteCsv("shapes.txt", new[] { "shape_id,shape_pt_lat,shape_pt_lon,shape_pt_sequence,shape_dist_traveled" },
                feed.Shapes.Select(s => $"{Csv(s.shape_id)},{s.shape_pt_lat.ToString(CultureInfo.InvariantCulture)},{s.shape_pt_lon.ToString(CultureInfo.InvariantCulture)},{s.shape_pt_sequence},{s.shape_dist_traveled.ToString("0.###", CultureInfo.InvariantCulture)}"));
    }

    private void WriteCsv(string name, IEnumerable<string> header, IEnumerable<string> rows)
    {
        var path = Path.Combine(_dir, name);
        using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
        foreach (var h in header) sw.WriteLine(h);
        foreach (var r in rows) sw.WriteLine(r);
        Console.WriteLine($"Wrote {name}");
    }

    private static string Csv(string? s)
    {
        s ??= "";
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        return s;
    }
}
