namespace ISTools.Tests;

static class Fixtures
{
    public static string Path(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(System.IO.Path.Combine(dir.FullName, "tests", "fixtures")))
            dir = dir.Parent;
        if (dir is null)
            throw new DirectoryNotFoundException("Could not locate tests/fixtures above the test output directory.");
        return System.IO.Path.Combine([dir.FullName, "tests", "fixtures", .. parts]);
    }
}
