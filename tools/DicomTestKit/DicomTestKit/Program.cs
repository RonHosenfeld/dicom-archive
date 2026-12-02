using System.CommandLine;
using DicomTestKit.Cli;

var root = new RootCommand(
    "DicomTestKit: send local DICOM, generate realistic synthetic exams (incl. mammography with tomosynthesis), " +
    "build patient histories with priors, receive, and query/retrieve.");
root.Options.Add(CliCommon.Config);
root.Options.Add(CliCommon.CallingAe);

root.Subcommands.Add(BasicCommands.Targets());
root.Subcommands.Add(BasicCommands.Echo());
root.Subcommands.Add(SendCommand.Create());
root.Subcommands.Add(GenCommand.Create());
root.Subcommands.Add(ScenarioCommand.Create());
root.Subcommands.Add(LibraryCommand.Create());
root.Subcommands.Add(DicomTestKit.Web.WebUi.Create());
root.Subcommands.Add(BasicCommands.Preview());
root.Subcommands.Add(PacsCommand.Create());
root.Subcommands.Add(QrCommands.Find());
root.Subcommands.Add(QrCommands.Move());
root.Subcommands.Add(QrCommands.Get());

return await root.Parse(args).InvokeAsync();
