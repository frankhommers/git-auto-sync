using Tomlet.Attributes;

namespace GitAutoSync.Core.Config;

public class RepoConfig
{
  [TomlProperty("path")] public string? Path { get; set; }
  [TomlProperty("name")] public string? Name { get; set; }
  [TomlProperty("hosts")] public List<string> Hosts { get; set; } = new();

  public bool MatchesHost(string? machineName = null)
  {
    if (Hosts == null || Hosts.Count == 0)
    {
      return true;
    }

    string host = machineName ?? Environment.MachineName;

    if (Hosts.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase)))
    {
      return true;
    }

    int dotIndex = host.IndexOf('.');
    if (dotIndex > 0)
    {
      string shortName = host[..dotIndex];
      if (Hosts.Any(h => string.Equals(h, shortName, StringComparison.OrdinalIgnoreCase)))
      {
        return true;
      }
    }

    return false;
  }
}
