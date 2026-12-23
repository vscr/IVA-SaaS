using System.Runtime.CompilerServices;

namespace IVA.HotelManagement.Tests;

internal static class TestModuleInit
{
    // Match the app (Program.cs / design-time factory): Npgsql maps DateTime to
    // `timestamp without time zone` and tolerates non-UTC Kind. Must run before any Npgsql use.
    [ModuleInitializer]
    internal static void Init()
        => AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
}
