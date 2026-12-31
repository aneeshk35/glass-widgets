using GlassWidgets;

// Runs every self-test in GlassWidgets.Core. `dotnet run -- Name` runs one group.
AppPaths.UseTemporary("tests");
return await SelfTests.RunAll([typeof(SelfTests).Assembly], args);
