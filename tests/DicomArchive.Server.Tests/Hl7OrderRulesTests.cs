using DicomArchive.Server.Data;
using DicomArchive.Server.Services.Hl7;
using Xunit;

namespace DicomArchive.Server.Tests;

public class Hl7OrderRulesTests
{
    [Theory]
    [InlineData("NW", null, "scheduled", "scheduled")]
    [InlineData("NW", "IP", "scheduled", "in_progress")]
    [InlineData("XO", null, "cancelled", "scheduled")]      // a changed order is live again
    [InlineData("CA", null, "scheduled", "cancelled")]
    [InlineData("OC", null, "scheduled", "cancelled")]
    [InlineData("DC", null, "in_progress", "cancelled")]
    [InlineData("HD", null, "scheduled", "held")]
    [InlineData("RL", null, "held", "scheduled")]
    [InlineData("SC", "CM", "scheduled", "completed")]
    [InlineData("SC", "CA", "scheduled", "cancelled")]
    [InlineData("SC", "ZZ", "held", "held")]                // unknown status: unchanged
    public void Order_control_and_status_map_to_archive_status(string control, string? orderStatus, string current, string expected)
    {
        var o = new OrderInfo { Control = control, OrderStatus = orderStatus };
        Assert.Equal(expected, Hl7OrderService.NextStatus(current, o));
    }

    private static readonly List<ProcedureModalityMapping> Map =
    [
        new() { ProcedureCode = "MAMSCR", Modality = "MG" },
        new() { DescriptionPattern = "ULTRASOUND|\\bUS\\b", Modality = "US" },
        new() { DescriptionPattern = "[invalid", Modality = "XX" },    // a bad row must not break resolution
        new() { DescriptionPattern = "MAMMO", Modality = "MG" },
    ];

    [Fact]
    public void Modality_resolution_precedence()
    {
        // IPC-5 beats everything
        Assert.Equal("CT", Hl7OrderService.ResolveModality(new OrderInfo { ModalityHint = "CT", ProcedureCode = "MAMSCR" }, Map));
        // procedure code map beats OBR-24 and patterns (case-insensitive)
        Assert.Equal("MG", Hl7OrderService.ResolveModality(new OrderInfo { ProcedureCode = "mamscr", DiagnosticSection = "US" }, Map));
        // OBR-24 only when it is a DICOM modality
        Assert.Equal("US", Hl7OrderService.ResolveModality(new OrderInfo { ProcedureCode = "X1", DiagnosticSection = "US" }, Map));
        Assert.Equal("MG", Hl7OrderService.ResolveModality(new OrderInfo { DiagnosticSection = "RAD", ProcedureDescription = "Screening mammo" }, Map));
        // description patterns in order, invalid pattern skipped
        Assert.Equal("US", Hl7OrderService.ResolveModality(new OrderInfo { ProcedureDescription = "Breast ultrasound left" }, Map));
        Assert.Null(Hl7OrderService.ResolveModality(new OrderInfo { ProcedureDescription = "CT CHEST" }, Map));
    }
}
