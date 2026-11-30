using System.Net;
using System.Net.Sockets;
using DicomTestKit.Net;
using DicomTestKit.QueryRetrieve;
using DicomTestKit.Synth;
using FellowOakDicom;

namespace DicomTestKit.Tests;

/// <summary>generate -> C-STORE -> C-FIND -> C-MOVE (PACS A to PACS B) -> C-GET, all in-process.</summary>
public sealed class RoundTripTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "dtk-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    [Fact(Timeout = 120_000)]
    public async Task Send_Find_Move_Get()
    {
        var portA = FreePort(); var portB = FreePort();
        var b = new DicomTarget("b", "PACS_B", "localhost", portB);
        using var pacsB = new TestPacs(new TestPacsOptions { AeTitle = "PACS_B", Port = portB, StoreDir = Path.Combine(_root, "b") });
        using var pacsA = new TestPacs(new TestPacsOptions
        {
            AeTitle = "PACS_A", Port = portA, StoreDir = Path.Combine(_root, "a"),
            MoveDestinations = new Dictionary<string, DicomTarget>(StringComparer.OrdinalIgnoreCase) { ["PACS_B"] = b },
        });
        pacsA.Start(); pacsB.Start();
        var a = new DicomTarget("a", "PACS_A", "localhost", portA);

        var rng = new Random(5);
        var patient = FakeIdentities.NewPatient(rng);
        var options = new ExamOptions { Type = ExamType.MgScreeningDbt, Scale = Scale.Tiny, Projections = true };
        var study = ExamGenerator.NewStudy(rng, DateOnly.FromDateTime(DateTime.Today), options);
        var items = ExamGenerator.Generate(patient, study, options).Select(g => new SendItem(g.Label, () => g.File)).ToList();

        var sent = await new StoreScu(a, "TEST_SCU").SendAsync(items);
        Assert.Equal(0, sent.Failed);
        Assert.Equal(16, sent.Sent);   // 4 views x (FFDM, DBT, synthesized 2D, projections)
        Assert.Equal(16, pacsA.Index.Count);

        // C-FIND at study level returns one study with computed counts
        var q = QrScu.DefaultKeys(QrLevel.Study);
        q.AddOrUpdate(DicomTag.PatientID, patient.PatientId);
        var studies = await QrScu.FindAsync(a, "TEST_SCU", q);
        var s = Assert.Single(studies);
        Assert.Equal(study.StudyUid, s.GetString(DicomTag.StudyInstanceUID));
        Assert.Equal("16", s.GetString(DicomTag.NumberOfStudyRelatedInstances));
        Assert.Equal("MG", s.GetString(DicomTag.ModalitiesInStudy));

        // Wildcard name match
        var byName = QrScu.DefaultKeys(QrLevel.Study);
        byName.AddOrUpdate(DicomTag.PatientName, patient.FamilyName[..3] + "*");
        Assert.NotEmpty(await QrScu.FindAsync(a, "TEST_SCU", byName));

        // C-MOVE A -> B
        var moved = await QrScu.MoveAsync(a, "TEST_SCU", "PACS_B", QrScu.Identifier(QrLevel.Study, studyUid: study.StudyUid));
        Assert.True(moved.Ok, moved.FinalStatus);
        Assert.Equal(16, moved.Completed);
        Assert.Equal(16, pacsB.Index.Count);

        // Unknown move destination is refused
        var refused = await QrScu.MoveAsync(a, "TEST_SCU", "NOBODY", QrScu.Identifier(QrLevel.Study, studyUid: study.StudyUid));
        Assert.False(refused.Ok);

        // C-GET from B into a local folder; the multi-frame DBT survives intact
        var got = await QrScu.GetAsync(b, "TEST_SCU", QrScu.Identifier(QrLevel.Study, studyUid: study.StudyUid), Path.Combine(_root, "get"));
        Assert.True(got.Ok, got.FinalStatus);
        Assert.Equal(16, got.Completed);
        Assert.Equal(0, got.Failed);
        Assert.Equal(16, got.Files.Count);
        Assert.Equal(0, got.StoresAfterFinal);   // every sub-operation arrived before the final response
        var tomo = got.Files.Select(f => DicomFile.Open(f)).First(f =>
            f.Dataset.GetString(DicomTag.SOPClassUID) == MammoGenerator.BreastTomo);
        var frames = tomo.Dataset.GetSingleValue<int>(DicomTag.NumberOfFrames);
        var rows = tomo.Dataset.GetSingleValue<int>(DicomTag.Rows);
        var cols = tomo.Dataset.GetSingleValue<int>(DicomTag.Columns);
        Assert.Equal((long)frames * rows * cols * 2, tomo.Dataset.GetDicomItem<DicomElement>(DicomTag.PixelData).Buffer.Size);
    }

    [Fact(Timeout = 30_000)]
    public async Task Echo_and_unreachable_target()
    {
        var port = FreePort();
        using var pacs = new TestPacs(new TestPacsOptions { AeTitle = "ECHO_TEST", Port = port });
        pacs.Start();
        var (ok, _, _) = await StoreScu.EchoAsync(new DicomTarget("e", "ECHO_TEST", "localhost", port), "TEST_SCU");
        Assert.True(ok);
        var (bad, msg, _) = await StoreScu.EchoAsync(new DicomTarget("x", "NOPE", "localhost", FreePort()), "TEST_SCU");
        Assert.False(bad);
        Assert.False(string.IsNullOrEmpty(msg));
    }
}
