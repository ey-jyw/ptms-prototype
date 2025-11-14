using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Google.Protobuf;
using ProtoBuf;
using Microsoft.Extensions.Logging;
using TransitRealtime;

internal static class Program
{

    private static string BuildSiriVmUrl(string datasetId, string apiKey)
    {
        return $"https://data.bus-data.dft.gov.uk/api/v1/datafeed/{WebUtility.UrlEncode(datasetId)}/?api_key={apiKey}";
    }


    private static async Task<int> Main(string[] args)
    {
        var logger = CreateLogger();

        logger.LogInformation("SIRI-VM -> GTFS-RT converter starting (net9.0)...");
        logger.LogInformation("Usage: SiriVmToGtfsRt <datasetId> <outputDir> [pollSeconds] [port] [apiKey]");
        if (args.Length < 3)
        {
            logger.LogError("Missing required arguments. Expected: <datasetId> <outputDir> <apiKey> [pollSeconds] [port]");
            return 1;
        }

        var datasetId = args[0];
        var outputDir = args[1];
        var apiKey = args[2];

        var pollSeconds = args.Length >= 4 && int.TryParse(args[3], out var s) && s > 0 ? s : 5;
        var port = args.Length >= 5 && int.TryParse(args[4], out var p) && p > 0 ? p : 8888;

        Directory.CreateDirectory(outputDir);
        logger.LogInformation("Dataset ID : {datasetId}", datasetId);
        logger.LogInformation("Output dir : {outputDir}", Path.GetFullPath(outputDir));
        logger.LogInformation("Poll every : {sec}s", pollSeconds);
        logger.LogInformation("HTTP port  : {port}", port);
        logger.LogInformation("API key    : [hidden - {len} chars]", apiKey.Length);

        using var cts = new CancellationTokenSource();
        var escTask = Task.Run(() => WaitForEscToExit(logger, cts));

        // start HTTP server
        var httpTask = Task.Run(() => StartHttpServer(outputDir, port, logger, cts.Token));

        var http = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        });
        http.Timeout = TimeSpan.FromSeconds(30);

        var url = BuildSiriVmUrl(datasetId, apiKey);

        int consecutiveErrors = 0;
        const int maxBackoffSeconds = 60;

        while (!cts.IsCancellationRequested)
        {
            var tickStart = DateTimeOffset.UtcNow;
            try
            {
                logger.LogDebug("Polling SIRI-VM: {url}", url);

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("Accept", "application/xml,text/xml,application/siri+xml");

                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    logger.LogWarning("HTTP {code} from SIRI-VM.", (int)resp.StatusCode);
                }

                // Read body (it may be XML or gzipped XML via server-level compression)
                var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024, leaveOpen: false);
                var xml = await reader.ReadToEndAsync(cts.Token);

                if (string.IsNullOrWhiteSpace(xml))
                {
                    logger.LogWarning("Empty response body.");
                }
                else
                {
                    var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
                    logger.LogDebug("Parsed XML length = {len} chars", xml.Length);

                    var positions = ExtractVehiclePositions(doc, logger);
                    logger.LogInformation("Extracted {count} vehicle positions.", positions.Count);

                    FeedMessage feed = BuildGtfsRtFeed(positions, logger);
                    var outPath = Path.Combine(
                        outputDir,
                        $"vehicle_positions_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss_fff}.pb");

                    await using (var fs = File.Create(outPath))
                    {
                        Serializer.Serialize(fs, feed);
                        await fs.FlushAsync(cts.Token);
                    }

                    logger.LogInformation("Wrote GTFS-RT file: {path} ({bytes} bytes)", outPath, new FileInfo(outPath).Length);

                    consecutiveErrors = 0; // reset on success
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // graceful exit
                break;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                logger.LogError(ex, "Error during poll/convert. Consecutive errors={count}", consecutiveErrors);
                var backoff = Math.Min((int)Math.Pow(2, Math.Min(consecutiveErrors, 5)), maxBackoffSeconds);
                logger.LogWarning("Backing off for {sec}s due to errors.", backoff);

                try { await Task.Delay(TimeSpan.FromSeconds(backoff), cts.Token); } catch { /* ignore */ }
            }

            // Sleep until next poll (account for elapsed)
            var elapsed = DateTimeOffset.UtcNow - tickStart;
            var remaining = TimeSpan.FromSeconds(pollSeconds) - elapsed;
            if (remaining > TimeSpan.Zero)
            {
                try { await Task.Delay(remaining, cts.Token); } catch { /* ignore */ }
            }
        }

        logger.LogInformation("Shutting down. Goodbye!");
        return 0;
    }

    private static async Task WaitForEscToExit(ILogger logger, CancellationTokenSource cts)
    {
        logger.LogInformation("Press ESC to stop.");
        while (!cts.IsCancellationRequested)
        {
            if (Console.KeyAvailable)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Escape)
                {
                    logger.LogInformation("ESC pressed. Stopping...");
                    cts.Cancel();
                    return;
                }
            }

            await Task.Delay(100);
        }
    }

    // ---------- Data model used between SIRI and GTFS-RT ----------
    private sealed record VmVehicle(
        string VehicleRef,
        double? Lat,
        double? Lon,
        float? Bearing,
        DateTimeOffset? RecordedAtTime,
        string? LineRef,
        string? DirectionRef,
        string? OperatorRef,
        string? DatedVehicleJourneyRef,
        string? DataFrameRefStartDate // yyyymmdd inferred from DataFrameRef if possible
    );

    private static List<VmVehicle> ExtractVehiclePositions(XDocument siri, ILogger logger)
    {
        // SIRI-VM can come as ServiceDelivery/VehicleMonitoringDelivery/VehicleActivity
        // Namespaces vary; use LocalName checks.
        var list = new List<VmVehicle>();

        var root = siri.Root;
        if (root == null)
        {
            logger.LogWarning("No XML root element.");
            return list;
        }

        var serviceDelivery = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "ServiceDelivery");
        if (serviceDelivery == null)
        {
            // some providers wrap directly
            serviceDelivery = root;
        }

        var activities = serviceDelivery
            .Descendants()
            .Where(e => e.Name.LocalName == "VehicleActivity");

        int idx = 0;

        foreach (var act in activities)
        {
            idx++;
            try
            {
                var recordedAt = GetDateTime(act, "RecordedAtTime");

                var mvj = act.Descendants().FirstOrDefault(e => e.Name.LocalName == "MonitoredVehicleJourney");
                if (mvj == null) continue;

                string vehicleRef = GetString(mvj, "VehicleRef") ?? GetString(act, "VehicleRef") ?? $"unknown_{idx}";

                string? lineRef = GetString(mvj, "LineRef");
                string? directionRef = GetString(mvj, "DirectionRef");
                string? operatorRef = GetString(mvj, "OperatorRef");

                // Position might be nested in VehicleLocation or in a Location element
                var vehLoc = mvj.Descendants().FirstOrDefault(e => e.Name.LocalName == "VehicleLocation")
                          ?? mvj.Descendants().FirstOrDefault(e => e.Name.LocalName == "Location");

                double? lat = null, lon = null;
                if (vehLoc != null)
                {
                    lat = GetDouble(vehLoc, "Latitude");
                    lon = GetDouble(vehLoc, "Longitude");
                    if (lat is null || lon is null)
                    {
                        // Some feeds use attributes or a single element with "Lat/Lon"
                        lat ??= TryParseDouble(GetString(vehLoc, "Lat") ?? vehLoc.Attribute("lat")?.Value);
                        lon ??= TryParseDouble(GetString(vehLoc, "Long") ?? GetString(vehLoc, "Lon") ?? vehLoc.Attribute("lon")?.Value);
                    }
                }

                float? bearing = (float?)GetDouble(mvj, "Bearing");

                // Trip info from FramedVehicleJourneyRef
                string? datedVehicleJourneyRef = null;
                string? dataFrameRef = null;
                var fvjr = mvj.Descendants().FirstOrDefault(e => e.Name.LocalName == "FramedVehicleJourneyRef");
                if (fvjr != null)
                {
                    datedVehicleJourneyRef = GetString(fvjr, "DatedVehicleJourneyRef");
                    dataFrameRef = GetString(fvjr, "DataFrameRef");
                }

                // Try to coerce a start date (yyyyMMdd) from DataFrameRef if it looks like a date
                string? startDate = TryParseDateToYyyyMmDd(dataFrameRef);

                list.Add(new VmVehicle(
                    VehicleRef: vehicleRef,
                    Lat: lat,
                    Lon: lon,
                    Bearing: bearing,
                    RecordedAtTime: recordedAt,
                    LineRef: lineRef,
                    DirectionRef: directionRef,
                    OperatorRef: operatorRef,
                    DatedVehicleJourneyRef: datedVehicleJourneyRef,
                    DataFrameRefStartDate: startDate
                ));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to parse VehicleActivity #{idx}", idx);
            }
        }

        return list;
    }

    private static FeedMessage BuildGtfsRtFeed(List<VmVehicle> vehicles, ILogger logger)
    {
        var fm = new FeedMessage
        {
            Header = new FeedHeader
            {
                GtfsRealtimeVersion = "2.0",
                Timestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            }
        };

        fm.Header.incrementality = FeedHeader.Incrementality.FullDataset;

        int i = 0;
        foreach (var v in vehicles)
        {
            i++;
            if (v.Lat is null || v.Lon is null) continue; // skip vehicles without coords

            var entity = new FeedEntity
            {
                Id = $"{v.VehicleRef}-{i}"
            };

            var vp = new VehiclePosition
            {
                Vehicle = new VehicleDescriptor
                {
                    Id = v.VehicleRef,
                    // Label could be Operator + Line
                    Label = string.Join(" ", new[] { v.OperatorRef, v.LineRef }.Where(s => !string.IsNullOrWhiteSpace(s)))
                },
                Position = new Position
                {
                    Latitude = (float)(v.Lat ?? 0),
                    Longitude = (float)(v.Lon ?? 0),
                }
            };

            if (v.Bearing is not null)
                vp.Position.Bearing = v.Bearing.Value;

            if (v.RecordedAtTime is not null)
                vp.Timestamp = (ulong)v.RecordedAtTime.Value.ToUnixTimeSeconds();

            // TripDescriptor if we can infer one from SIRI
            if (!string.IsNullOrWhiteSpace(v.DatedVehicleJourneyRef) || !string.IsNullOrWhiteSpace(v.DataFrameRefStartDate))
            {
                vp.Trip = new TripDescriptor
                {
                    TripId = v.DatedVehicleJourneyRef ?? "",
                    StartDate = v.DataFrameRefStartDate ?? ""
                };
            }

            entity.Vehicle = vp;
            fm.Entities.Add(entity);
        }

        logger.LogDebug("GTFS-RT feed contains {n} entities.", fm.Entities.Count);
        return fm;
    }

    // ---------- XML helpers ----------
    private static string? GetString(XElement parent, string localName) =>
        parent.Descendants().FirstOrDefault(e => e.Name.LocalName == localName)?.Value?.Trim();

    private static double? GetDouble(XElement parent, string localName)
    {
        var s = GetString(parent, localName);
        return TryParseDouble(s);
    }

    private static double? TryParseDouble(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out d)) return d;
        return null;
    }

    private static DateTimeOffset? GetDateTime(XElement parent, string localName)
    {
        var s = GetString(parent, localName);
        if (string.IsNullOrWhiteSpace(s)) return null;

        // Handle common SIRI ISO 8601 formats
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
            return dto;

        return null;
    }

    private static string? TryParseDateToYyyyMmDd(string? s)
    {
        // Many feeds use yyyy-MM-dd, yyyyMMdd, or ISO dates
        if (string.IsNullOrWhiteSpace(s)) return null;

        // Exact yyyymmdd
        if (s.Length == 8 && int.TryParse(s, out _))
            return s;

        // Try general parse and then format
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            return dt.ToString("yyyyMMdd");

        // Try take first 10 chars like 2025-11-10
        if (s.Length >= 10)
        {
            var maybe = s.Substring(0, 10);
            if (DateTime.TryParse(maybe, out dt))
                return dt.ToString("yyyyMMdd");
        }

        return null;
    }

    // ---------- Logging ----------
    private static ILogger CreateLogger()
    {
        using var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder
                .SetMinimumLevel(LogLevel.Debug)
                .AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.TimestampFormat = "HH:mm:ss ";
                    o.UseUtcTimestamp = false;
                    o.IncludeScopes = false;
                });
        });

        // Important: keep factory alive; simplest is to build a static logger.
        // We'll instead build a separate factory-less logger to avoid disposal issues.
        var lf = LoggerFactory.Create(builder =>
        {
            builder
                .SetMinimumLevel(LogLevel.Debug)
                .AddSimpleConsole(o =>
                {
                    o.SingleLine = true;
                    o.TimestampFormat = "HH:mm:ss ";
                });
        });

        return lf.CreateLogger("SiriVmToGtfsRt");
    }

    private static async Task StartHttpServer(string directory, int port, ILogger logger, CancellationToken token)
    {
        var prefix = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();

        try
        {
            listener.Prefixes.Add(prefix);
            listener.Start();
            logger.LogInformation("HTTP server listening on {prefix}", prefix);
        }
        catch (HttpListenerException ex)
        {
            logger.LogError(ex, "Failed to start HttpListener. Try running as Administrator or add a URLACL: netsh http add urlacl url={prefix} user=Everyone", prefix);
            return;
        }

        while (!token.IsCancellationRequested)
        {
            HttpListenerContext? ctx = null;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch (ObjectDisposedException) { break; }
            catch (HttpListenerException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "HttpListener.GetContextAsync failed.");
                continue;
            }

            _ = Task.Run(() => HandleRequest(ctx, directory, logger));
        }

        try { listener.Stop(); } catch { /* ignore */ }
        logger.LogInformation("HTTP server stopped.");
    }

    private static void HandleRequest(HttpListenerContext ctx, string directory, ILogger logger)
    {
        try
        {
            var req = ctx.Request;
            var res = ctx.Response;
            res.Headers.Add("Access-Control-Allow-Origin", "*");

            var path = req.Url?.AbsolutePath?.TrimEnd('/') ?? "/";
            if (path.Equals("/", StringComparison.OrdinalIgnoreCase))
            {
                // List files (newest first)
                var files = Directory.Exists(directory)
                    ? new DirectoryInfo(directory).GetFiles("*.pb").OrderByDescending(f => f.LastWriteTimeUtc).ToList()
                    : new List<FileInfo>();

                var sb = new StringBuilder();
                sb.AppendLine("<!doctype html><html><head><meta charset=\"utf-8\"/><title>GTFS-RT files</title>");
                sb.AppendLine("<style>body{font-family:Segoe UI,Arial;margin:1.5rem}li{margin:.25rem 0}</style></head><body>");
                sb.AppendLine("<h2>GTFS-Realtime files</h2>");
                sb.AppendLine("<p><a href=\"/latest\">/latest</a> returns the most recent .pb file.</p>");
                sb.AppendLine("<ul>");
                foreach (var f in files)
                {
                    var name = WebUtility.UrlEncode(f.Name);
                    sb.AppendLine($"<li><a href=\"/files/{name}\">{WebUtility.HtmlEncode(f.Name)}</a> &nbsp; <small>{f.LastWriteTime} &middot; {f.Length} bytes</small></li>");
                }
                sb.AppendLine("</ul></body></html>");

                WriteUtf8Html(res, sb.ToString(), HttpStatusCode.OK);
                return;
            }

            if (path.Equals("/latest", StringComparison.OrdinalIgnoreCase))
            {
                var latest = GetLatestPb(directory);
                if (latest == null)
                {
                    NotFound(res, "No .pb files found");
                    return;
                }
                SendFile(res, latest);
                return;
            }

            if (path.StartsWith("/files/", StringComparison.OrdinalIgnoreCase))
            {
                var fileName = path.Substring("/files/".Length);
                fileName = WebUtility.UrlDecode(fileName);
                var full = Path.GetFullPath(Path.Combine(directory, fileName ?? string.Empty));
                if (!full.StartsWith(Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase))
                {
                    Forbidden(res, "Invalid path.");
                    return;
                }
                if (!File.Exists(full))
                {
                    NotFound(res, "File not found.");
                    return;
                }
                SendFile(res, new FileInfo(full));
                return;
            }

            NotFound(res, "Unknown endpoint.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "HTTP request handling failed.");
            try { InternalError(ctx.Response, ex.Message); } catch { /* ignore */ }
        }
        finally
        {
            try { ctx.Response.OutputStream.Close(); } catch { /* ignore */ }
            try { ctx.Response.Close(); } catch { /* ignore */ }
        }
    }

    private static FileInfo? GetLatestPb(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        return new DirectoryInfo(directory).GetFiles("*.pb").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
    }

    private static void SendFile(HttpListenerResponse res, FileInfo file)
    {
        res.StatusCode = (int)HttpStatusCode.OK;
        res.ContentType = "application/octet-stream";
        res.AddHeader("Content-Disposition", $"inline; filename=\"{file.Name}\"");
        res.AddHeader("Cache-Control", "no-cache");
        using var fs = file.OpenRead();
        fs.CopyTo(res.OutputStream);
    }

    private static void NotFound(HttpListenerResponse res, string msg)
    {
        res.StatusCode = (int)HttpStatusCode.NotFound;
        WriteUtf8Html(res, $"<h3>404 Not Found</h3><p>{WebUtility.HtmlEncode(msg)}</p>", HttpStatusCode.NotFound);
    }

    private static void Forbidden(HttpListenerResponse res, string msg)
    {
        res.StatusCode = (int)HttpStatusCode.Forbidden;
        WriteUtf8Html(res, $"<h3>403 Forbidden</h3><p>{WebUtility.HtmlEncode(msg)}</p>", HttpStatusCode.Forbidden);
    }

    private static void InternalError(HttpListenerResponse res, string msg)
    {
        res.StatusCode = (int)HttpStatusCode.InternalServerError;
        WriteUtf8Html(res, $"<h3>500 Internal Server Error</h3><p>{WebUtility.HtmlEncode(msg)}</p>", HttpStatusCode.InternalServerError);
    }

    private static void WriteUtf8Html(HttpListenerResponse res, string html, HttpStatusCode code)
    {
        res.StatusCode = (int)code;
        res.ContentType = "text/html; charset=utf-8";
        var bytes = Encoding.UTF8.GetBytes(html);
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes, 0, bytes.Length);
    }

}
