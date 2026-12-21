using System.Security.Cryptography;

namespace TODOLISTAPI.Services;

// ============================================================
// TASK ATTACHMENT STORAGE
// ------------------------------------------------------------
// Everything that touches the filesystem for Task Attachments
// lives in this one class, so the controller can stay about
// authorization and HTTP.
//
// RULES ENFORCED HERE (do not relax these in the controller):
//
// 1. THE CLIENT NEVER NAMES A FILE.
//    Incoming names/content types are only used for validation
//    and display. The stored name is a server-generated GUID and
//    the stored path is built from it, so path traversal
//    ("../../appsettings.json") is structurally impossible rather
//    than filtered.
//
// 2. THE BYTES DECIDE THE TYPE, NOT THE EXTENSION.
//    ValidateAndDetectAsync reads the first bytes of the upload and
//    matches them against the four allowed formats (PDF, JPEG, PNG,
//    WebP). A ".pdf" that is really a .exe is rejected; the
//    extension is only checked for consistency with the detected
//    content.
//
// 3. NOTHING IS WRITTEN UNTIL IT HAS BEEN VALIDATED.
//    Quick rejections (empty, wrong extension, too large) happen
//    before the stream is touched at all. The size limit is also
//    enforced while copying, because Content-Length can lie.
//
// 4. FILES ARE NEVER SERVED DIRECTLY.
//    There is no static-files middleware in this API. A file only
//    leaves the server through TaskAttachmentsController, which
//    has already checked task ownership / group membership.
//
// 5. DELETES ARE CONTAINED.
//    ResolvePhysicalPath() refuses anything that would end up
//    outside the upload root, and Delete() only ever removes the
//    single file plus its now-empty per-task folder.
// ============================================================

/// <summary>Result of validating an incoming upload.</summary>
public sealed record ValidatedUpload(
    string DetectedContentType,
    string Extension,
    long FileSize);

/// <summary>Raised for a bad upload. Carries the HTTP status the controller should return.</summary>
public sealed class AttachmentValidationException : Exception
{
    public int StatusCode { get; }

    public AttachmentValidationException(string message, int statusCode = 400)
        : base(message)
    {
        StatusCode = statusCode;
    }
}

public sealed class TaskAttachmentStorage
{
    // ------------------------------------------------------------
    // LIMITS
    // ------------------------------------------------------------
    /// <summary>10 MB per attachment. Server-side truth; the app checks the same number.</summary>
    public const long MaxFileSizeBytes = 10L * 1024 * 1024;

    /// <summary>How many bytes are inspected to identify the format.</summary>
    private const int HeaderLength = 64;

    /// <summary>Folder under the content root. Kept as one constant so the
    /// controller and a deployment script can never disagree.</summary>
    public const string RelativeFolder = "Uploads/TaskAttachments";

    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".jpg", ".jpeg", ".png", ".webp" };

    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<TaskAttachmentStorage> _logger;

    public TaskAttachmentStorage(
        IWebHostEnvironment environment,
        ILogger<TaskAttachmentStorage> logger)
    {
        _environment = environment;
        _logger = logger;
    }

    /// <summary>
    /// Absolute upload root. ContentRootPath (not WebRootPath) on purpose:
    /// wwwroot is the public web root, and these files must NOT be public.
    /// </summary>
    public string RootPath
    {
        get
        {
            var root = Path.GetFullPath(
                Path.Combine(_environment.ContentRootPath, "Uploads", "TaskAttachments"));

            return root;
        }
    }

    // ------------------------------------------------------------
    // VALIDATE
    // ------------------------------------------------------------

    /// <summary>
    /// Checks one uploaded file end-to-end: non-empty, allowed extension,
    /// allowed size, and a real content signature. Returns the content type
    /// that was DETECTED, never one the client sent.
    /// </summary>
    /// <exception cref="AttachmentValidationException">with the right HTTP status</exception>
    public async Task<ValidatedUpload> ValidateAsync(
        IFormFile? file,
        CancellationToken cancellationToken = default)
    {
        if (file == null || file.Length <= 0)
        {
            throw new AttachmentValidationException("Please select a valid file.");
        }

        if (file.Length > MaxFileSizeBytes)
        {
            throw new AttachmentValidationException(
                "File size exceeds the maximum limit of 10 MB.",
                StatusCodes.Status413PayloadTooLarge);
        }

        // The original name is display metadata, so reading the extension from
        // it is fine — but the result is only a hint used to cross-check the
        // bytes below, never the thing that decides what this file is.
        var extension = Path.GetExtension(file.FileName ?? string.Empty);

        if (string.IsNullOrWhiteSpace(extension) || !AllowedExtensions.Contains(extension))
        {
            throw new AttachmentValidationException(
                "Unsupported file type. Please select an image or PDF.");
        }

        // Read the header without consuming the request stream.
        var header = new byte[HeaderLength];
        int read;

        await using (var stream = file.OpenReadStream())
        {
            read = await ReadAtLeastAsync(stream, header, cancellationToken);
        }

        var detected = DetectContentType(header.AsSpan(0, read));

        if (detected == null)
        {
            // Either the bytes are not an allowed format, or the file is too
            // short to be one. Both cases are the same answer for the user.
            throw new AttachmentValidationException(
                "Unsupported file type. Please select an image or PDF.");
        }

        var normalisedExtension = extension.ToLowerInvariant();

        // The extension must agree with the content. "photo.png" that is really
        // a JPEG is rejected rather than silently stored as .png — the stored
        // extension and Content-Type must describe the same thing.
        if (!ExtensionMatchesContent(normalisedExtension, detected))
        {
            throw new AttachmentValidationException(
                "Unsupported file type. Please select an image or PDF.");
        }

        if (detected == "image/jpeg")
        {
            normalisedExtension = ".jpg";
        }

        return new ValidatedUpload(detected, normalisedExtension.TrimStart('.'), file.Length);
    }

    // ------------------------------------------------------------
    // SAVE
    // ------------------------------------------------------------

    /// <summary>
    /// Copies a validated upload to disk under a new GUID name and returns
    /// the metadata that belongs in the database.
    /// </summary>
    public async Task<(string StoredFileName, string RelativePath, string FullPath, long Size)> SaveAsync(
        IFormFile file,
        int taskId,
        ValidatedUpload validated,
        CancellationToken cancellationToken = default)
    {
        var storedFileName = $"{CryptographicRandom()}{"." + validated.Extension}";
        var relativePath = Path.Combine(taskId.ToString(), storedFileName);
        var fullPath = ResolvePhysicalPath(relativePath);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        long written = 0;

        try
        {
            await using var target = new FileStream(
                fullPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                useAsync: true);

            await using var source = file.OpenReadStream();

            var buffer = new byte[64 * 1024];
            int count;

            while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                written += count;

                // Content-Length is a hint from the client. The real limit is
                // enforced on the bytes that actually arrive.
                if (written > MaxFileSizeBytes)
                {
                    throw new AttachmentValidationException(
                        "File size exceeds the maximum limit of 10 MB.",
                        StatusCodes.Status413PayloadTooLarge);
                }

                await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
        }
        catch
        {
            // Never leave a partial file behind.
            TryDeleteFile(fullPath);
            throw;
        }

        if (written <= 0)
        {
            TryDeleteFile(fullPath);
            throw new AttachmentValidationException("Please select a valid file.");
        }

        return (storedFileName, relativePath, fullPath, written);
    }

    // ------------------------------------------------------------
    // RESOLVE / READ / DELETE
    // ------------------------------------------------------------

    /// <summary>
    /// Turns a database FilePath (relative) into an absolute path that is
    /// guaranteed to sit inside the upload root. Anything else throws.
    /// </summary>
    public string ResolvePhysicalPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidOperationException("Attachment storage path is missing.");
        }

        var root = RootPath;
        var candidate = Path.GetFullPath(Path.Combine(root, relativePath));

        // Belt and braces: even with a GUID filename, verify containment.
        // The comparison includes the trailing separator so "root-other"
        // cannot pass as "root".
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Attachment storage path is outside the upload directory.");
        }

        return candidate;
    }

    public bool FileExists(string relativePath)
    {
        var path = ResolvePhysicalPath(relativePath);

        return File.Exists(path);
    }

    public async Task<Stream?> OpenReadAsync(string relativePath)
    {
        var path = ResolvePhysicalPath(relativePath);

        if (!File.Exists(path))
        {
            return null;
        }

        return new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            useAsync: true);
    }

    /// <summary>
    /// Deletes one stored file and, if that emptied the per-task folder,
    /// the folder too. Missing files are not an error: the database row is
    /// the record of truth, and the user asked for it to be gone.
    /// </summary>
    public void Delete(string relativePath)
    {
        string fullPath;

        try
        {
            fullPath = ResolvePhysicalPath(relativePath);
        }
        catch (InvalidOperationException ex)
        {
            // A bad path in the database must not turn into a delete outside
            // the upload directory. Log and stop.
            _logger.LogWarning(ex, "Refused to delete attachment outside the upload directory.");
            return;
        }

        TryDeleteFile(fullPath);

        try
        {
            var folder = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(folder) &&
                Directory.Exists(folder) &&
                Directory.EnumerateFileSystemEntries(folder).Any() == false)
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex)
        {
            // A leftover empty folder is harmless; never fail the request on it.
            _logger.LogWarning(ex, "Could not remove empty attachment folder.");
        }
    }

    /// <summary>
    /// Makes the original filename safe to DISPLAY and to put in a
    /// Content-Disposition header: no paths, no control characters, no
    /// leading dots, bounded length.
    /// </summary>
    public static string CleanOriginalFileName(string? fileName)
    {
        var name = fileName ?? string.Empty;

        // Some pickers send a full path; keep only the last segment.
        var lastSlash = name.LastIndexOfAny(new[] { '/', '\\' });
        if (lastSlash >= 0)
        {
            name = name[(lastSlash + 1)..];
        }

        name = new string(name.Where(ch => !char.IsControl(ch)).ToArray()).Trim();

        // A name made only of dots, or a hidden-file style name, is not useful.
        while (name.StartsWith('.'))
        {
            name = name[1..];
        }

        if (name.Length == 0)
        {
            name = "attachment";
        }

        return name.Length > 255 ? name[^255..] : name;
    }

    // ------------------------------------------------------------
    // PRIVATE HELPERS
    // ------------------------------------------------------------

    private static string CryptographicRandom()
    {
        // 16 random bytes as lower-case hex: the "a83f21c9..." style id.
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    private void TryDeleteFile(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete attachment file {Path}", fullPath);
        }
    }

    private static async Task<int> ReadAtLeastAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        int total = 0;

        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(
                buffer.AsMemory(total, buffer.Length - total), cancellationToken);

            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>
    /// Identifies an allowed format from its magic bytes.
    ///
    ///   PDF   %PDF-            (25 50 44 46 2D)
    ///   JPEG  FF D8 FF         (every JPEG starts with SOI + a marker)
    ///   PNG   89 50 4E 47 0D 0A 1A 0A
    ///   WebP  "RIFF" .... "WEBP"
    ///
    /// Returns null for anything else — including SVG, GIF, BMP, TIFF and
    /// Office documents, which are deliberately not supported.
    /// </summary>
    private static string? DetectContentType(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 5 &&
            header[0] == 0x25 && header[1] == 0x50 && header[2] == 0x44 &&
            header[3] == 0x46 && header[4] == 0x2D)
        {
            return "application/pdf";
        }

        if (header.Length >= 3 &&
            header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (header.Length >= 8 &&
            header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47 &&
            header[4] == 0x0D && header[5] == 0x0A && header[6] == 0x1A && header[7] == 0x0A)
        {
            return "image/png";
        }

        if (header.Length >= 12 &&
            header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46 &&
            header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
        {
            return "image/webp";
        }

        return null;
    }

    private static bool ExtensionMatchesContent(string extension, string detectedContentType) =>
        detectedContentType switch
        {
            "application/pdf" => extension == ".pdf",
            "image/jpeg" => extension is ".jpg" or ".jpeg",
            "image/png" => extension == ".png",
            "image/webp" => extension == ".webp",
            _ => false
        };
}
