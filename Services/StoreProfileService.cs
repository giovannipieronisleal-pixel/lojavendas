using System.Text.Json;
using lojavendas.Models;

namespace lojavendas.Services;

/// <summary>
/// Persiste localmente as informações da loja e gera o texto de nota/cupom fiscal da compra.
/// </summary>
public static class StoreProfileService
{
    private static readonly object SyncLock = new();
    private static StoreProfile? _cachedProfile;

    public static event EventHandler<StoreProfile>? ProfileChanged;

    private static string ProfileFilePath =>
        Path.Combine(FileSystem.AppDataDirectory, "store_profile.json");

    public static StoreProfile Load()
    {
        lock (SyncLock)
        {
            if (_cachedProfile is not null)
                return _cachedProfile;

            try
            {
                var path = ProfileFilePath;
                if (File.Exists(path))
                {
                    var json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<StoreProfile>(json);
                    if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.Name))
                    {
                        _cachedProfile = Normalize(loaded);
                        return _cachedProfile;
                    }
                }
            }
            catch
            {
                // Ignora arquivo corrompido e usa o padrão
            }

            _cachedProfile = new StoreProfile
            {
                Name = "Loja Centro",
                FooterMessage = "Obrigado pela preferência!"
            };
            return _cachedProfile;
        }
    }

    public static StoreProfile Save(StoreProfile input)
    {
        if (string.IsNullOrWhiteSpace(input.Name))
            throw new ArgumentException("Informe o nome da loja que aparecerá no cabeçalho da nota.");
        if (!StoreProfile.IsValidCnpjOrEmpty(input.Cnpj))
            throw new ArgumentException("Informe um CNPJ válido com 14 dígitos (ou deixe em branco).");

        var normalized = Normalize(input);
        lock (SyncLock)
        {
            var path = ProfileFilePath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
            _cachedProfile = normalized;
        }

        ProfileChanged?.Invoke(null, normalized);
        return normalized;
    }

    internal static void ResetCacheForTests()
    {
        lock (SyncLock)
        {
            _cachedProfile = null;
        }
    }

    private static StoreProfile Normalize(StoreProfile profile) => new()
    {
        Name = profile.Name.Trim(),
        LegalName = (profile.LegalName ?? string.Empty).Trim(),
        Cnpj = StoreProfile.FormatCnpj(profile.Cnpj),
        StateRegistration = (profile.StateRegistration ?? string.Empty).Trim(),
        MunicipalRegistration = (profile.MunicipalRegistration ?? string.Empty).Trim(),
        Address = (profile.Address ?? string.Empty).Trim(),
        CityState = (profile.CityState ?? string.Empty).Trim(),
        Phone = (profile.Phone ?? string.Empty).Trim(),
        FooterMessage = string.IsNullOrWhiteSpace(profile.FooterMessage)
            ? "Obrigado pela preferência!"
            : profile.FooterMessage.Trim()
    };
}
