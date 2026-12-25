using System.Collections.Concurrent;
using System.Net;

namespace PrinterChooser.Ipp;

/// <summary>
/// Linux and macOS: a minimal driverless IPP printer that accepts PDF. CUPS talks to it like
/// to a network printer. Jobs count as completed once received, so a dialog that is left open
/// never blocks the queue.
/// </summary>
internal sealed class IppReceiver : JobReceiver
{
    private const ushort Ok = 0x0000, BadRequest = 0x0400, NotPossible = 0x0404, NotFound = 0x0406,
        FormatNotSupported = 0x040A, InternalError = 0x0500, OperationNotSupported = 0x0501, VersionNotSupported = 0x0503;

    private const ushort PrintJobOp = 0x02, ValidateJob = 0x04, CreateJob = 0x05, SendDocument = 0x06,
        CancelJob = 0x08, GetJobAttributes = 0x09, GetJobs = 0x0A, GetPrinterAttributes = 0x0B;

    private const int StatePending = 3, StateCanceled = 7, StateAborted = 8, StateCompleted = 9;

    private static readonly string BaseUri = $"ipp://127.0.0.1:{Program.Port}/ipp/print";

    private static readonly (string Name, int Width, int Height)[] Sizes =
    [
        ("iso_a4_210x297mm", 21000, 29700), ("na_letter_8.5x11in", 21590, 27940),
        ("iso_a3_297x420mm", 29700, 42000), ("iso_a5_148x210mm", 14800, 21000),
        ("iso_a6_105x148mm", 10500, 14800), ("iso_b5_176x250mm", 17600, 25000),
        ("na_legal_8.5x14in", 21590, 35560), ("na_ledger_11x17in", 27940, 43180),
        ("na_executive_7.25x10.5in", 18415, 26670), ("na_index-4x6_4x6in", 10160, 15240),
        ("iso_dl_110x220mm", 11000, 22000), ("iso_c5_162x229mm", 16200, 22900),
        ("na_number-10_4.125x9.5in", 10478, 24130),
    ];

    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<int, JobRecord> _jobs = new();
    private readonly long _started = Environment.TickCount64;
    private int _lastJobId;

    private sealed class JobRecord
    {
        public required int Id { get; init; }
        public required IppRequest Request { get; init; }
        public int State = StatePending;
        public required int Created { get; init; }
        public int? Finished;
    }

    protected override void Listen()
    {
        // Not "localhost": HttpListener would bind that name to one address family only.
        _listener.Prefixes.Add($"http://127.0.0.1:{Program.Port}/");
        _listener.Start();
        _ = AcceptAsync();
    }

    public override void Dispose() => _listener.Close();

    private async Task AcceptAsync()
    {
        while (true)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
            _ = Task.Run(() => ServeAsync(context));
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            // Browsers cannot send this content type cross-origin without a preflight request,
            // which keeps web pages from printing here.
            if (context.Request.HttpMethod != "POST" || context.Request.ContentType != "application/ipp")
            {
                response.StatusCode = 400;
                response.Close();
                return;
            }

            var body = context.Request.InputStream;
            var request = await IppRequest.ReadAsync(body);
            byte[] reply;
            try
            {
                reply = await HandleAsync(request, body);
            }
            catch (Exception e)
            {
                Log.Write($"receiving a job failed: {e.Message}");
                reply = new IppWriter(request, InternalError).Finish();
            }

            await body.CopyToAsync(Stream.Null); // keep the connection usable
            response.ContentType = "application/ipp";
            response.ContentLength64 = reply.Length;
            await response.OutputStream.WriteAsync(reply);
            response.Close();
        }
        catch (Exception e)
        {
            Log.Write($"bad request: {e.Message}");
            response.Abort();
        }
    }

    private async Task<byte[]> HandleAsync(IppRequest request, Stream document)
    {
        if (request.MajorVersion is not (1 or 2)) return Status(request, VersionNotSupported);
        if (!request.IsWellFormed) return Status(request, BadRequest);

        switch (request.Operation)
        {
            case GetPrinterAttributes:
                return PrinterAttributes(request);
            case ValidateJob:
                return Status(request, FormatIsSupported(request) ? Ok : FormatNotSupported);
            case PrintJobOp:
            {
                if (!FormatIsSupported(request)) return Status(request, FormatNotSupported);
                var job = AddJob(request);
                return JobReply(request, job, await ReceiveAsync(job, document));
            }
            case CreateJob:
                return JobReply(request, AddJob(request), Ok);
            case SendDocument:
            {
                if (!request.Has("last-document")) return Status(request, BadRequest);
                if (FindJob(request) is not { } job) return Status(request, NotFound);
                if (job.State != StatePending) return Status(request, NotPossible);
                if (!FormatIsSupported(request)) return JobReply(request, job, FormatNotSupported);
                return JobReply(request, job, await ReceiveAsync(job, document));
            }
            case CancelJob:
            {
                if (FindJob(request) is not { } job) return Status(request, NotFound);
                if (job.State != StatePending) return Status(request, NotPossible);
                job.State = StateCanceled;
                job.Finished = UpTime;
                return Status(request, Ok);
            }
            case GetJobAttributes:
            {
                if (FindJob(request) is not { } job) return Status(request, NotFound);
                var writer = new IppWriter(request, Ok, request.RequestedAttributes);
                WriteJob(writer, job);
                return writer.Finish();
            }
            case GetJobs:
            {
                var completed = request.GetString("which-jobs") == "completed";
                // RFC 8011 section 4.2.6.1: only these two unless the client asks for more.
                var writer = new IppWriter(request, Ok,
                    request.RequestedAttributes.Count > 0 ? request.RequestedAttributes : ["job-id", "job-uri"]);
                foreach (var job in _jobs.Values.Where(j => j.State != StatePending == completed).OrderByDescending(j => j.Id))
                    WriteJob(writer, job);
                return writer.Finish();
            }
            default:
                return Status(request, OperationNotSupported);
        }
    }

    private static byte[] Status(IppRequest request, ushort status) => new IppWriter(request, status).Finish();

    private static bool FormatIsSupported(IppRequest request) =>
        request.GetString("document-format") is null or "application/pdf" or "application/octet-stream";

    private JobRecord AddJob(IppRequest request)
    {
        var job = new JobRecord { Id = Interlocked.Increment(ref _lastJobId), Request = request, Created = UpTime };
        _jobs[job.Id] = job;
        _jobs.TryRemove(job.Id - 100, out _); // only recent jobs are ever asked about
        return job;
    }

    private JobRecord? FindJob(IppRequest request)
    {
        var id = request.GetInt("job-id");
        if (id is null && request.GetString("job-uri") is { } uri && int.TryParse(uri.AsSpan(uri.LastIndexOf('/') + 1), out var parsed))
            id = parsed;
        return id is { } key ? _jobs.GetValueOrDefault(key) : null;
    }

    private async Task<ushort> ReceiveAsync(JobRecord record, Stream document)
    {
        var request = record.Request;
        var job = new PrintJob(NewJobDirectory())
        {
            Owner = request.GetString("requesting-user-name") ?? "",
            Title = request.GetString("job-name") is { Length: > 0 } title ? title : "Untitled document",
            Copies = Math.Clamp(request.GetInt("copies") ?? 1, 1, 999),
            Media = request.GetString("media"),
            // CUPS always sends the queue's defaults, so "one-sided" and "color" do not mean
            // that the user asked for them. Leave those to the real printer.
            Duplex = request.GetString("sides") switch
            {
                "two-sided-long-edge" => Duplex.LongEdge,
                "two-sided-short-edge" => Duplex.ShortEdge,
                _ => Duplex.PrinterDefault,
            },
            Color = request.GetString("print-color-mode") == "monochrome" ? ColorMode.Grayscale : ColorMode.PrinterDefault,
        };

        record.State = StateAborted; // until proven otherwise
        record.Finished = UpTime;
        try
        {
            if (!await job.ReceiveAsync(document))
            {
                job.Dispose();
                return FormatNotSupported;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
        record.State = StateCompleted;
        Publish(job);
        return Ok;
    }

    private byte[] JobReply(IppRequest request, JobRecord job, ushort status)
    {
        var writer = new IppWriter(request, status);
        WriteJob(writer, job);
        return writer.Finish();
    }

    private void WriteJob(IppWriter w, JobRecord job)
    {
        w.Group(Tag.JobGroup);
        w.Number(Tag.Integer, "job-id", job.Id);
        w.String(Tag.Uri, "job-uri", $"{BaseUri}/{job.Id}");
        w.String(Tag.Uri, "job-printer-uri", BaseUri);
        w.String(Tag.Name, "job-name", job.Request.GetString("job-name") ?? "Untitled document");
        w.String(Tag.Name, "job-originating-user-name", job.Request.GetString("requesting-user-name") ?? "anonymous");
        w.Number(Tag.Enum, "job-state", job.State);
        w.String(Tag.Keyword, "job-state-reasons", job.State switch
        {
            StateCompleted => "job-completed-successfully",
            StateCanceled => "job-canceled-by-user",
            StateAborted => "aborted-by-system",
            _ => "job-incoming",
        });
        w.Number(Tag.Integer, "job-printer-up-time", UpTime);
        w.Number(Tag.Integer, "time-at-creation", job.Created);
        foreach (var name in (string[])["time-at-processing", "time-at-completed"])
        {
            if (job.Finished is { } time) w.Number(Tag.Integer, name, time);
            else w.NoValue(name);
        }
    }

    private int UpTime => (int)((Environment.TickCount64 - _started) / 1000) + 1;

    private byte[] PrinterAttributes(IppRequest request)
    {
        var w = new IppWriter(request, Ok, request.RequestedAttributes);
        w.Group(Tag.PrinterGroup);
        w.String(Tag.Uri, "printer-uri-supported", BaseUri);
        w.String(Tag.Keyword, "uri-security-supported", "none");
        w.String(Tag.Keyword, "uri-authentication-supported", "none");
        w.String(Tag.Name, "printer-name", Program.QueueName);
        w.String(Tag.Text, "printer-info", "Printer Chooser");
        w.String(Tag.Text, "printer-location", "");
        w.String(Tag.Text, "printer-make-and-model", "Printer Chooser");
        w.String(Tag.Text, "printer-device-id", "MFG:Printer;MDL:Chooser;CMD:PDF;");
        w.String(Tag.Uri, "printer-uuid", "urn:uuid:5a0c2f7e-6d0b-4c53-9b7a-2f1f8f0e8639");
        w.Number(Tag.Enum, "printer-state", 3); // idle
        w.String(Tag.Keyword, "printer-state-reasons", "none");
        w.Boolean("printer-is-accepting-jobs", true);
        w.Number(Tag.Integer, "queued-job-count", 0);
        w.Number(Tag.Integer, "printer-up-time", UpTime);
        w.String(Tag.Keyword, "ipp-versions-supported", "1.1", "2.0");
        w.Number(Tag.Enum, "operations-supported", PrintJobOp, ValidateJob, CreateJob, SendDocument,
            CancelJob, GetJobAttributes, GetJobs, GetPrinterAttributes);
        w.Boolean("multiple-document-jobs-supported", false);
        w.Number(Tag.Integer, "multiple-operation-time-out", 60);
        w.String(Tag.Charset, "charset-configured", "utf-8");
        w.String(Tag.Charset, "charset-supported", "utf-8");
        w.String(Tag.Language, "natural-language-configured", "en");
        w.String(Tag.Language, "generated-natural-language-supported", "en");
        w.String(Tag.MimeType, "document-format-default", "application/pdf");
        w.String(Tag.MimeType, "document-format-supported", "application/pdf");
        w.String(Tag.Keyword, "compression-supported", "none");
        w.String(Tag.Keyword, "pdl-override-supported", "attempted");
        w.String(Tag.Keyword, "job-creation-attributes-supported", "copies", "media", "media-col", "sides", "print-color-mode");

        w.Number(Tag.Integer, "copies-default", 1);
        w.Range("copies-supported", 1, 999);
        w.String(Tag.Keyword, "sides-default", "one-sided");
        w.String(Tag.Keyword, "sides-supported", "one-sided", "two-sided-long-edge", "two-sided-short-edge");
        w.Boolean("color-supported", true);
        w.String(Tag.Keyword, "print-color-mode-default", "color");
        w.String(Tag.Keyword, "print-color-mode-supported", "color", "monochrome");
        w.Number(Tag.Enum, "print-quality-default", 4);
        w.Number(Tag.Enum, "print-quality-supported", 4);
        w.Resolution("printer-resolution-default", 600);
        w.Resolution("printer-resolution-supported", 600);
        w.Number(Tag.Enum, "finishings-default", 3);
        w.Number(Tag.Enum, "finishings-supported", 3);
        w.String(Tag.Keyword, "output-bin-default", "face-down");
        w.String(Tag.Keyword, "output-bin-supported", "face-down");

        var defaultSize = UsesLetter() ? Sizes[1] : Sizes[0];
        w.String(Tag.Keyword, "media-default", defaultSize.Name);
        w.String(Tag.Keyword, "media-ready", defaultSize.Name);
        w.String(Tag.Keyword, "media-supported",
            [.. Sizes.Select(s => s.Name), "custom_min_50x50mm", "custom_max_1200x1200mm"]);
        w.String(Tag.Keyword, "media-col-supported", "media-size", "media-top-margin", "media-bottom-margin",
            "media-left-margin", "media-right-margin");
        foreach (var side in (string[])["top", "bottom", "left", "right"])
            w.Number(Tag.Integer, $"media-{side}-margin-supported", 0);
        WriteMediaCol(w, "media-col-default", () => WriteSize(w, defaultSize.Width, defaultSize.Height));
        WriteMediaCol(w, "media-col-ready", () => WriteSize(w, defaultSize.Width, defaultSize.Height));

        var name = "media-size-supported";
        foreach (var size in Sizes)
        {
            w.Collection(name, () => WriteSize(w, size.Width, size.Height));
            name = "";
        }
        w.Collection("", () => WriteCustomSize(w));

        name = "media-col-database";
        foreach (var size in Sizes)
        {
            WriteMediaCol(w, name, () => WriteSize(w, size.Width, size.Height));
            name = "";
        }
        WriteMediaCol(w, "", () => WriteCustomSize(w));
        return w.Finish();
    }

    private static void WriteMediaCol(IppWriter w, string name, Action writeSize) => w.Collection(name, () =>
    {
        w.Member("media-size");
        w.Collection("", writeSize);
        foreach (var side in (string[])["top", "bottom", "left", "right"])
        {
            w.Member($"media-{side}-margin");
            w.Number(Tag.Integer, "", 0); // the real printer applies its own margins
        }
    });

    private static void WriteSize(IppWriter w, int width, int height)
    {
        w.Member("x-dimension");
        w.Number(Tag.Integer, "", width);
        w.Member("y-dimension");
        w.Number(Tag.Integer, "", height);
    }

    private static void WriteCustomSize(IppWriter w)
    {
        w.Member("x-dimension");
        w.Range("", 5000, 120000);
        w.Member("y-dimension");
        w.Range("", 5000, 120000);
    }

    /// <summary>The locale that determines the default paper size.</summary>
    public static string PaperLocale => new[] { "LC_ALL", "LC_PAPER", "LANG" }
        .Select(Environment.GetEnvironmentVariable).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";

    private static bool UsesLetter() => PaperLocale.Contains("_US") || PaperLocale.Contains("_CA");
}
