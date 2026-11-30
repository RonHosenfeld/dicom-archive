var builder = DistributedApplication.CreateBuilder(args);

// ── Shared secret for agent ↔ server auth ───────────────────────────────────
// In production, use a proper secret store. For local dev, generate one.
var agentApiKey = builder.AddParameter("agent-api-key", secret: true);

// ── Postgres ──────────────────────────────────────────────────────────────────
var postgres = builder.AddPostgres("postgres")
    .WithPgAdmin()
    .AddDatabase("dicom-archive");

// ── Azure Storage (Azurite emulator for local dev) ─────────────────────────
var storage = builder.AddAzureStorage("azure-storage")
    .RunAsEmulator(emulator =>
        emulator.WithArgs("--disableProductStyleUrl"));  // path-style URLs for Docker networking
var blobs = storage.AddBlobs("blobs");

// ── Seq (structured logging) ─────────────────────────────────────────────────
var seq = builder.AddSeq("seq")
    .ExcludeFromManifest();                 // ephemeral — no volume, resets each run

// ── .NET Server ───────────────────────────────────────────────────────────────
var server = builder.AddDotnetProject("dicom-server", "../../server-dotnet/DicomArchive.Server/DicomArchive.Server.csproj")
    .WithReference(postgres)
    .WaitFor(postgres)
    .WithReference(blobs)
    .WaitFor(storage)
    .WithReference(seq)
    .WithEnvironment("STORAGE_BACKEND",  "azure")
    .WithEnvironment("AZURE_CONTAINER",  "dicom-files")
    .WithEnvironment("AGENT_API_KEY",    agentApiKey)
    .WithEnvironment("HL7_ENABLED",      "true")          // MLLP on 2575: `dicomtestkit scenario --order`
    .WithEnvironment("HL7_LISTEN_PORT",  "2575")
    .WithEnvironment("QR_ENABLED",       "true")          // Query/Retrieve SCP: `dicomtestkit find --to archive-qr`
    .WithEnvironment("QR_AE_TITLE",      "ARCHIVE_QR")
    .WithEnvironment("QR_LISTEN_PORT",   "11120")
    .WithHttpEndpoint(port: 8080, name: "web");

// ── Python Ingest Agent (native process) ────────────────────────────────────
// The agent has NO database access and NO cloud storage credentials.
// It communicates with the server via the 3-step ingest handshake and
// uploads files directly to blob storage using pre-signed URLs from the server.
builder.AddExecutable("dicom-agent", "bash", "../../agent", "run.sh")
    .WaitFor(server)
    .WithEnvironment("AE_TITLE",           "ARCHIVE_SCP")
    .WithEnvironment("LISTEN_PORT",        "11112")
    .WithEnvironment("SERVER_URL",         server.GetEndpoint("web"))
    .WithEnvironment("AGENT_API_KEY",      agentApiKey)
    .WithEnvironment("UPLOAD_WORKERS",     "4")
    .WithEnvironment("STAGING_PATH",       "../data/staging")
    .WithEnvironment("QUARANTINE_PATH",    "../data/quarantine")
    .WithEnvironment("SEQ_URL",            seq.GetEndpoint("http"));

// ── Remote Agents (poll server for pending routes, forward to test PACS) ────
for (int i = 1; i <= 3; i++)
{
    var agentName = $"dicom-agent-remote-{i}";
    var aeTitle = $"REMOTE_AGENT_{i}";
    var hostPort = 11112 + i; // 11113, 11114, 11115

    builder.AddExecutable(agentName, "bash", "../../agent", "run.sh")
        .WaitFor(server)
        .WithEnvironment("AE_TITLE",                     aeTitle)
        .WithEnvironment("LISTEN_PORT",                   hostPort.ToString())
        .WithEnvironment("SERVER_URL",                    server.GetEndpoint("web"))
        .WithEnvironment("AGENT_API_KEY",                 agentApiKey)
        .WithEnvironment("UPLOAD_WORKERS",                "2")
        .WithEnvironment("STAGING_PATH",                  $"../data/remote-{i.ToString()}-staging")
        .WithEnvironment("QUARANTINE_PATH",               $"../data/remote-{i.ToString()}-quarantine")
        .WithEnvironment("REMOTE_ROUTING_ENABLED",        "true")
        .WithEnvironment("PULL_WORKERS",                  "2")
        .WithEnvironment("INSTANCE_CONCURRENCY",         "4")
        .WithEnvironment("SEQ_URL",                       seq.GetEndpoint("http"));
}

// ── Test PACS (DicomTestKit `pacs`: Storage + Query/Retrieve SCP) ──────────
// Each stores what it receives under data/test-pacs-N so it can also answer C-FIND / C-MOVE / C-GET.
var testPacsPorts = new List<(string Name, string AeTitle, int DicomPort, int HttpPort)>();
for (int i = 1; i <= 3; i++)
{
    var pacsName = $"test-pacs-{i}";
    var aeTitle = $"TEST_PACS_{i}";
    var dicomHostPort = 10103 + i; // 10104, 10105, 10106
    var httpHostPort = 18080 + i;  // 18081, 18082, 18083
    var storeDir = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "..", "data", pacsName));

    builder.AddDotnetProject(pacsName, "../../tools/DicomTestKit/DicomTestKit/DicomTestKit.csproj")
        .WithArgs("pacs", "--store-dir", storeDir)
        .WithEnvironment("AE_TITLE",     aeTitle)
        .WithEnvironment("LISTEN_PORT",  dicomHostPort.ToString())
        .WithEnvironment("HTTP_PORT",    httpHostPort.ToString());

    testPacsPorts.Add((pacsName, aeTitle, dicomHostPort, httpHostPort));
}

// ── DicomTestKit web UI (send / generate / scenarios / query-retrieve) ──────
// http://localhost:8090. Its embedded receive PACS is DTK_SCP on 11199.
builder.AddDotnetProject("dicom-testkit", "../../tools/DicomTestKit/DicomTestKit/DicomTestKit.csproj")
    .WithArgs("ui", "--port", "8090")
    .WaitFor(server);

// Inject test-pacs URLs into the server so it can proxy browser requests
for (int i = 0; i < testPacsPorts.Count; i++)
{
    var (name, aeTitle, dicomPort, httpPort) = testPacsPorts[i];
    var idx = i + 1;
    server
        .WithEnvironment($"TEST_PACS_{idx}_URL", $"http://localhost:{httpPort.ToString()}")
        .WithEnvironment($"TEST_PACS_{idx}_AE", aeTitle)
        .WithEnvironment($"TEST_PACS_{idx}_PORT", dicomPort.ToString());
}

builder.Build().Run();
