using System.Text.Json;

namespace Dwa.Client.Local;

public sealed record RoomSecrets(Uri Server, Guid RoomId, string RoomName, byte[] RoomSecret, byte[] PasswordKey, string Name, string MemberSecret);

public static class SecretStore
{
    public static void Save(RoomSecrets s) => Save(s, DwaPaths.ConfigDir);

    public static RoomSecrets? Load(Guid roomId) => Load(roomId, DwaPaths.ConfigDir);

    public static IReadOnlyList<RoomSecrets> All() => All(DwaPaths.ConfigDir);

    public static void Delete(Guid roomId) => Delete(roomId, DwaPaths.ConfigDir);

    private static string RoomsDir(string configDir) => Path.Combine(configDir, "rooms");

    private static string FileFor(Guid roomId, string configDir) => Path.Combine(RoomsDir(configDir), $"{roomId:D}.json");

    internal static void Save(RoomSecrets s, string configDir)
    {
        DwaPaths.EnsurePrivateDir(configDir);
        DwaPaths.EnsurePrivateDir(RoomsDir(configDir));
        DwaPaths.WritePrivate(FileFor(s.RoomId, configDir), JsonSerializer.SerializeToUtf8Bytes(s, ClientJson.Default.RoomSecrets));
    }

    internal static RoomSecrets? Load(Guid roomId, string configDir) => Read(FileFor(roomId, configDir));

    internal static IReadOnlyList<RoomSecrets> All(string configDir) =>
        Directory.Exists(RoomsDir(configDir))
            ? Directory.EnumerateFiles(RoomsDir(configDir), "*.json").Select(Read).OfType<RoomSecrets>().ToList()
            : [];

    internal static void Delete(Guid roomId, string configDir) => File.Delete(FileFor(roomId, configDir));

    private static RoomSecrets? Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), ClientJson.Default.RoomSecrets);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }
}
