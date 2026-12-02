using System.Net.Sockets;
using System.Text;
using DicomTestKit.Synth;

namespace DicomTestKit.Hl7;

/// <summary>Builds ORM^O01 orders matching what the archive's OrderMessageReader expects, and sends them over MLLP.</summary>
public static class OrderSender
{
    private const char Sb = '\x0B', Eb = '\x1C', Cr = '\r';

    public static string BuildOrm(PatientIdentity p, StudyInfo s, string modality, DateTime scheduled, string control = "NW")
    {
        string Esc(string v) => v.Replace("\\", "\\E\\").Replace("|", "\\F\\").Replace("^", "\\S\\").Replace("&", "\\T\\").Replace("~", "\\R\\");
        var now = DateTime.Now.ToString("yyyyMMddHHmmss");
        var sched = scheduled.ToString("yyyyMMddHHmm");
        var placer = "P" + s.Accession;
        var referring = s.ReferringPhysician;   // Family^Given -> XCN components 2 and 3
        var segments = new[]
        {
            $"MSH|^~\\&|DICOMTESTKIT|DTK|ARCHIVE|ARCHIVE|{now}||ORM^O01|DTK{now}{Random.Shared.Next(1000, 9999)}|P|2.3.1",
            $"PID|1||{Esc(p.PatientId)}^^^{Esc(p.Issuer)}^MR||{Esc(p.FamilyName)}^{Esc(p.GivenName)}||{p.BirthDate:yyyyMMdd}|{p.Sex}",
            $"PV1|1|O",
            $"ORC|{control}|{placer}|{s.Accession}||SC||^^^{sched}||{now}|||^{referring}",
            $"OBR|1|{placer}|{s.Accession}|{Esc(s.ProcedureCode)}^{Esc(s.Description)}|||{now}|||||||||^{referring}||{s.Accession}||||||{modality}|||^^^{sched}",
        };
        return string.Join(Cr, segments) + Cr;
    }

    /// <summary>Sends one message and returns the ACK code (AA/AE/AR/CA/CE/CR) plus the raw ACK.</summary>
    public static async Task<(string Code, string Ack)> SendAsync(string host, int port, string message, CancellationToken ct = default)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await client.ConnectAsync(host, port, timeout.Token);
        var stream = client.GetStream();
        var bytes = Encoding.UTF8.GetBytes(Sb + message + Eb + Cr);
        await stream.WriteAsync(bytes, timeout.Token);

        var buf = new byte[8192];
        var sb = new StringBuilder();
        while (true)
        {
            int n = await stream.ReadAsync(buf, timeout.Token);
            if (n == 0) break;
            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
            if (sb.ToString().Contains(Eb)) break;
        }
        var ack = sb.ToString().Trim(Sb, Eb, Cr, '\n');
        var msa = ack.Split('\r', '\n').FirstOrDefault(l => l.StartsWith("MSA|"));
        var code = msa?.Split('|').ElementAtOrDefault(1) ?? "??";
        return (code, ack);
    }
}
