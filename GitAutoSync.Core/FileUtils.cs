namespace GitAutoSync.Core;

public static class FileUtils
{
  private static readonly StringComparison PathComparison =
    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
      ? StringComparison.OrdinalIgnoreCase
      : StringComparison.Ordinal;

  public static FileSystemInfo GetFileOrDirectory(string path)
  {
    if (Directory.Exists(path))
    {
      return new DirectoryInfo(path);
    }

    return new FileInfo(path);
  }

  public static bool IsDescendantOfDirectory(DirectoryInfo directoryInfo, FileSystemInfo descendant)
  {
    if (directoryInfo is null || descendant is null)
    {
      return false;
    }

    return IsDescendantOfDirectory(directoryInfo.FullName, descendant.FullName);
  }

  public static bool IsDescendantOfDirectory(string directoryPath, string candidatePath)
  {
    if (string.IsNullOrWhiteSpace(directoryPath) || string.IsNullOrWhiteSpace(candidatePath))
    {
      return false;
    }

    string normalizedDir = NormalizeDirectoryPath(directoryPath);
    string normalizedCandidate = NormalizeDirectoryPath(candidatePath);

    if (normalizedCandidate.Equals(normalizedDir, PathComparison))
    {
      return true;
    }

    string prefix = normalizedDir.EndsWith(Path.DirectorySeparatorChar)
      ? normalizedDir
      : normalizedDir + Path.DirectorySeparatorChar;

    return normalizedCandidate.StartsWith(prefix, PathComparison);
  }

  public static string GetExactPathName(string pathName)
  {
    if (string.IsNullOrWhiteSpace(pathName))
    {
      return pathName;
    }

    string fullPath = Path.GetFullPath(pathName);

    if (!(File.Exists(fullPath) || Directory.Exists(fullPath)))
    {
      return fullPath;
    }

    DirectoryInfo di = new(fullPath);
    if (di.Parent != null)
    {
      try
      {
        FileSystemInfo[] fileSystemInfos = di.Parent.GetFileSystemInfos(di.Name);
        if (fileSystemInfos.Length == 1)
        {
          return Path.Combine(
            GetExactPathName(di.Parent.FullName),
            fileSystemInfos[0].Name);
        }
      }
      catch (IOException)
      {
        return fullPath;
      }
      catch (UnauthorizedAccessException)
      {
        return fullPath;
      }

      return fullPath;
    }

    if (di.Name.EndsWith(":\\", StringComparison.Ordinal))
    {
      return di.Name.ToUpperInvariant(); // Windows Drive Letter
    }

    return di.Name;
  }

  private static string NormalizeDirectoryPath(string path)
  {
    string fullPath = Path.GetFullPath(path);
    string root = Path.GetPathRoot(fullPath) ?? string.Empty;
    if (fullPath.Length > root.Length)
    {
      fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    return fullPath;
  }
}
