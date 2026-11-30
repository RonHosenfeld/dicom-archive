using System.Numerics;

namespace DicomTestKit.Synth;

public sealed record PatientIdentity(
    string PatientId, string Issuer, string FamilyName, string GivenName, DateOnly BirthDate, char Sex, int Seed)
{
    public string DicomName => $"{FamilyName}^{GivenName}";

    public string AgeAt(DateOnly date)
    {
        int age = date.Year - BirthDate.Year - (date < BirthDate.AddYears(date.Year - BirthDate.Year) ? 1 : 0);
        return $"{Math.Clamp(age, 0, 999):000}Y";
    }
}

public sealed record StudyInfo(
    string StudyUid, DateOnly Date, TimeOnly Time, string Accession, string StudyId,
    string Description, string ReferringPhysician, string ProcedureCode);

/// <summary>Obviously-fake but realistic-looking demographics. IDs start with a recognisable prefix.</summary>
public static class FakeIdentities
{
    private static readonly string[] Family =
    [
        "Testwell", "Simmons", "Phantoma", "Rivera", "Okafor", "Lindqvist", "Nakamura", "Kowalski", "Haddad",
        "Fernsby", "Moreau", "Delgado", "Abernathy", "Quintero", "Varga", "Oyelaran", "Castellano", "Brightwater",
    ];
    private static readonly string[] GivenF =
    [
        "Maria", "Jennifer", "Linda", "Aiko", "Ngozi", "Ingrid", "Fatima", "Sofia", "Hannah", "Priya",
        "Elena", "Grace", "Mei", "Olga", "Rosa", "Amara", "Claire", "Daniela",
    ];
    private static readonly string[] GivenM =
    [
        "James", "Omar", "Hiroshi", "Lukas", "Carlos", "Samuel", "Arjun", "Pavel", "Tomas", "Kwame",
    ];
    private static readonly string[] Physicians =
    [
        "Lee^David", "Patel^Anita", "Chen^Wei", "Kim^Soo-Jin", "Garcia^Carlos", "Nguyen^Thi",
        "Williams^James", "Singh^Priya",
    ];

    public static PatientIdentity NewPatient(Random rng, char sex = 'F', string idPrefix = "SYN", string issuer = "DTK")
    {
        var birth = new DateOnly(rng.Next(1945, 1985), rng.Next(1, 13), rng.Next(1, 29));
        var given = sex == 'M' ? GivenM[rng.Next(GivenM.Length)] : GivenF[rng.Next(GivenF.Length)];
        var id = $"{idPrefix}{rng.Next(0, 10_000_000):0000000}";
        return new PatientIdentity(id, issuer, Family[rng.Next(Family.Length)], given, birth, sex,
            Noise.Seed(id, issuer));
    }

    public static StudyInfo NewStudy(Random rng, DateOnly date, string description, string procedureCode)
    {
        var time = new TimeOnly(rng.Next(7, 18), rng.Next(0, 60), rng.Next(0, 60));
        var acc = $"A{date:yyMMdd}{rng.Next(0, 100_000):00000}";
        return new StudyInfo(Uids.New(rng), date, time, acc, rng.Next(1000, 99999).ToString(),
            description, Physicians[rng.Next(Physicians.Length)], procedureCode);
    }

    public static string RandomPhysician(Random rng) => Physicians[rng.Next(Physicians.Length)];
}

/// <summary>UUID-derived UIDs (2.25.x). Drawn from the caller's RNG so --seed gives reproducible UIDs.</summary>
public static class Uids
{
    public static string New(Random rng)
    {
        var bytes = new byte[17];
        rng.NextBytes(bytes.AsSpan(0, 16));
        bytes[16] = 0; // keep positive
        return "2.25." + new BigInteger(bytes).ToString();
    }

    /// <summary>Deterministic UID derived from an existing one (for consistent remapping).</summary>
    public static string Derived(string original, string salt)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(salt + "|" + original));
        var bytes = new byte[17];
        hash.AsSpan(0, 16).CopyTo(bytes);
        return "2.25." + new BigInteger(bytes).ToString();
    }
}
