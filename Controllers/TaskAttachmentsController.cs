using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using TODOLISTAPI.Models;
using TODOLISTAPI.Services;

namespace TODOLISTAPI.Controllers
{
    // ============================================================
    // TASK ATTACHMENTS
    // ------------------------------------------------------------
    // Images and PDFs on personal tasks and group tasks.
    //
    //   POST   api/TaskAttachments/upload
    //   GET    api/TaskAttachments/task/{taskId}
    //   GET    api/TaskAttachments/{attachmentId}/download
    //   GET    api/TaskAttachments/{attachmentId}/view
    //   DELETE api/TaskAttachments/{attachmentId}
    //
    // Response envelope matches the rest of this API:
    //   { success, message, data }
    //
    // The controller is deliberately thin. Validation lives in
    // TaskAttachmentStorage, permissions live in
    // TaskAttachmentAccess, and this file only turns their answers
    // into HTTP.
    // ============================================================
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class TaskAttachmentsController : ControllerBase
    {
        private readonly TodoSmartAlertsContext _context;
        private readonly TaskAttachmentStorage _storage;
        private readonly TaskAttachmentAccess _access;

        public TaskAttachmentsController(
            TodoSmartAlertsContext context,
            TaskAttachmentStorage storage,
            TaskAttachmentAccess access)
        {
            _context = context;
            _storage = storage;
            _access = access;
        }

        // Same claim lookup as the other controllers: "UserId" first, then
        // the standard nameidentifier claim. The id ALWAYS comes from the
        // signed token — never from the request body.
        private int? GetCurrentUserId()
        {
            var claim =
                User.FindFirst("UserId")?.Value
                ?? User.FindFirstValue(ClaimTypes.NameIdentifier);

            return int.TryParse(claim, out var userId) ? userId : null;
        }

        // ============================================================
        // POST api/TaskAttachments/upload
        // ============================================================
        // multipart/form-data:
        //   TaskId   (int)
        //   File     (the image or PDF)
        //
        // One file per request. Multiple attachments come from calling
        // this repeatedly; nothing is ever replaced.
        // ============================================================
        [HttpPost("upload")]
        [RequestSizeLimit(20 * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 20 * 1024 * 1024)]
        public async Task<IActionResult> Upload(
            [FromForm] int taskId,
            IFormFile? file,
            CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                if (taskId <= 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "TaskId is required."
                    });
                }

                // Does the task exist? Answering "not found" and "not yours"
                // with the same 404 avoids confirming that other people's
                // task ids exist.
                var taskExists = await _context.Tasks
                    .AsNoTracking()
                    .AnyAsync(t => t.Id == taskId, cancellationToken);

                if (!taskExists)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                var access = await _access.ForTaskAsync(taskId, userId.Value, cancellationToken);

                // A Visibility-widened viewer can get AttachmentAccess.Read here
                // (view-only) without ever holding Upload — require the real
                // floor tier explicitly rather than just "not None", so a
                // view-only grant can never be used to upload a file.
                if (access != AttachmentAccess.Upload)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        success = false,
                        message = "You do not have permission to add attachments to this task."
                    });
                }

                // ---- validate the file (type, signature, size) ----
                ValidatedUpload validated;

                try
                {
                    validated = await _storage.ValidateAsync(file, cancellationToken);
                }
                catch (AttachmentValidationException ex)
                {
                    return StatusCode(ex.StatusCode, new
                    {
                        success = false,
                        message = ex.Message
                    });
                }

                // ---- write it to disk ----
                string storedFileName;
                string relativePath;
                long size;

                try
                {
                    (storedFileName, relativePath, _, size) = await _storage.SaveAsync(
                        file!, taskId, validated, cancellationToken);
                }
                catch (AttachmentValidationException ex)
                {
                    return StatusCode(ex.StatusCode, new
                    {
                        success = false,
                        message = ex.Message
                    });
                }

                // ---- write the row, cleaning the file up if that fails ----
                var attachment = new TaskAttachment
                {
                    TaskId = taskId,
                    UploadedBy = userId.Value,
                    OriginalFileName = TaskAttachmentStorage.CleanOriginalFileName(file!.FileName),
                    StoredFileName = storedFileName,
                    FileExtension = validated.Extension,
                    ContentType = validated.DetectedContentType,
                    FileSize = size,
                    FilePath = relativePath,
                    UploadedAt = AppClock.Now
                };

                try
                {
                    _context.TaskAttachments.Add(attachment);
                    await _context.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex)
                {
                    // The file is on disk but the row is not: remove the file so
                    // the upload directory can never collect orphans.
                    _storage.Delete(relativePath);

                    Console.WriteLine("Attachment Upload Save Error: " + ex.Message);

                    return StatusCode(500, new
                    {
                        success = false,
                        message = "File upload failed. Please try again."
                    });
                }

                var uploaderName = await GetUserNameAsync(userId.Value, cancellationToken);

                return StatusCode(StatusCodes.Status201Created, new
                {
                    success = true,
                    message = "Attachment uploaded successfully.",
                    data = ToDto(attachment, uploaderName, userId.Value)
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("Attachment Upload Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "File upload failed. Please try again."
                });
            }
        }

        // ============================================================
        // GET api/TaskAttachments/task/{taskId}
        // ============================================================
        // Every attachment on one task, oldest first. `canDelete` is
        // computed per row for the CURRENT user so the app can hide
        // the delete button; the API still enforces it on DELETE.
        // ============================================================
        [HttpGet("task/{taskId:int}")]
        public async Task<IActionResult> GetTaskAttachments(
            int taskId,
            CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var taskExists = await _context.Tasks
                    .AsNoTracking()
                    .AnyAsync(t => t.Id == taskId, cancellationToken);

                if (!taskExists)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Task not found."
                    });
                }

                var access = await _access.ForTaskAsync(taskId, userId.Value, cancellationToken);

                if (access == AttachmentAccess.None)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        success = false,
                        message = "You do not have permission to view this task's attachments."
                    });
                }

                var rows = await _context.TaskAttachments
                    .AsNoTracking()
                    .Where(a => a.TaskId == taskId)
                    .OrderBy(a => a.UploadedAt)
                    .ThenBy(a => a.Id)
                    .Select(a => new
                    {
                        a,
                        UploaderFirstName = a.UploadedByNavigation.FirstName,
                        UploaderLastName = a.UploadedByNavigation.LastName
                    })
                    .ToListAsync(cancellationToken);

                // Which of these files are actually still on disk? A missing
                // file is reported honestly instead of producing a broken
                // download link.
                var data = rows.Select(row => ToDto(
                    row.a,
                    BuildName(row.UploaderFirstName, row.UploaderLastName),
                    userId.Value,
                    fileAvailable: _storage.FileExists(row.a.FilePath))).ToList();

                return Ok(new
                {
                    success = true,
                    message = "Attachments fetched successfully.",
                    data
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("GetTaskAttachments Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to fetch attachments."
                });
            }
        }

        // ============================================================
        // GET api/TaskAttachments/{attachmentId}/download
        // ============================================================
        // Same bytes as /view, but Content-Disposition is "attachment"
        // so the client saves the file under its ORIGINAL name.
        // ============================================================
        [HttpGet("{attachmentId:int}/download")]
        public async Task<IActionResult> Download(
            int attachmentId,
            CancellationToken cancellationToken)
        {
            return await ServeFileAsync(attachmentId, asAttachment: true, cancellationToken);
        }

        // ============================================================
        // GET api/TaskAttachments/{attachmentId}/view
        // ============================================================
        // Content-Disposition is "inline" so an image or PDF can be
        // shown directly. Authorization is identical to download —
        // "view" is a convenience for clients, not a weaker check.
        // ============================================================
        [HttpGet("{attachmentId:int}/view")]
        public async Task<IActionResult> View(
            int attachmentId,
            CancellationToken cancellationToken)
        {
            return await ServeFileAsync(attachmentId, asAttachment: false, cancellationToken);
        }

        // ============================================================
        // DELETE api/TaskAttachments/{attachmentId}
        // ============================================================
        // Only the original uploader. No admin override.
        // ============================================================
        [HttpDelete("{attachmentId:int}")]
        public async Task<IActionResult> Delete(
            int attachmentId,
            CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var attachment = await _context.TaskAttachments
                    .FirstOrDefaultAsync(a => a.Id == attachmentId, cancellationToken);

                if (attachment == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Attachment not found."
                    });
                }

                var access = await _access.ForAttachmentAsync(attachment, userId.Value, cancellationToken);

                if (access != AttachmentAccess.Delete)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        success = false,
                        message = "Only the person who uploaded this attachment can delete it."
                    });
                }

                // Row first, then the file. If the database delete fails the
                // file is still there and nothing is lost; if the file delete
                // fails the row is gone and no endpoint can serve the bytes
                // anyway (a missing file is handled safely everywhere).
                var relativePath = attachment.FilePath;

                _context.TaskAttachments.Remove(attachment);
                await _context.SaveChangesAsync(cancellationToken);

                _storage.Delete(relativePath);

                return Ok(new
                {
                    success = true,
                    message = "Attachment deleted successfully.",
                    attachmentId
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("Delete Attachment Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to delete attachment."
                });
            }
        }

        // ============================================================
        // SHARED: stream one attachment after an access check
        // ============================================================
        private async Task<IActionResult> ServeFileAsync(
            int attachmentId,
            bool asAttachment,
            CancellationToken cancellationToken)
        {
            try
            {
                var userId = GetCurrentUserId();

                if (userId == null)
                {
                    return Unauthorized(new
                    {
                        success = false,
                        message = "User is not authenticated."
                    });
                }

                var attachment = await _context.TaskAttachments
                    .AsNoTracking()
                    .FirstOrDefaultAsync(a => a.Id == attachmentId, cancellationToken);

                if (attachment == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Attachment not found."
                    });
                }

                var access = await _access.ForAttachmentAsync(attachment, userId.Value, cancellationToken);

                if (access == AttachmentAccess.None)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        success = false,
                        message = "You do not have permission to access this attachment."
                    });
                }

                Stream? stream;

                try
                {
                    stream = await _storage.OpenReadAsync(attachment.FilePath);
                }
                catch (InvalidOperationException ex)
                {
                    // A stored path that escapes the upload root is a data
                    // problem, not a user error. Never serve it.
                    Console.WriteLine("Attachment Path Error: " + ex.Message);

                    return StatusCode(500, new
                    {
                        success = false,
                        message = "Attachment file is unavailable."
                    });
                }

                if (stream == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Attachment file is missing from storage."
                    });
                }

                // The stored content type was detected at upload time. The
                // fallback only matters for rows written by an older build.
                var contentType = string.IsNullOrWhiteSpace(attachment.ContentType)
                    ? "application/octet-stream"
                    : attachment.ContentType;

                Response.Headers["X-Content-Type-Options"] = "nosniff";

                // "inline" lets /view render in a browser or viewer;
                // "attachment" makes /download save the file under its
                // original name. Built here in full (ASCII fallback +
                // RFC 5987 UTF-8) so non-ASCII filenames survive.
                Response.Headers["Content-Disposition"] = BuildContentDisposition(
                    asAttachment ? "attachment" : "inline",
                    attachment.OriginalFileName);

                return File(stream, contentType, enableRangeProcessing: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Serve Attachment Error: " + ex.Message);

                return StatusCode(500, new
                {
                    success = false,
                    message = "Failed to open attachment."
                });
            }
        }

        // ============================================================
        // HELPERS
        // ============================================================
        private async Task<string> GetUserNameAsync(int userId, CancellationToken cancellationToken)
        {
            var user = await _context.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.FirstName, u.LastName })
                .FirstOrDefaultAsync(cancellationToken);

            return user == null ? "Unknown user" : BuildName(user.FirstName, user.LastName);
        }

        private static string BuildName(string? first, string? last)
        {
            var name = $"{first ?? ""} {last ?? ""}".Trim();

            return name.Length == 0 ? "Unknown user" : name;
        }

        /// <summary>
        /// Shape returned to the app. Mirrors the camelCase keys used by
        /// the rest of this API. FilePath / StoredFileName are NOT exposed:
        /// the client addresses files only by attachment id.
        /// </summary>
        private static object ToDto(
            TaskAttachment a,
            string uploaderName,
            int currentUserId,
            bool fileAvailable = true) => new
            {
                id = a.Id,
                taskId = a.TaskId,
                originalFileName = a.OriginalFileName,
                fileExtension = a.FileExtension,
                contentType = a.ContentType,
                fileSize = a.FileSize,
                uploadedBy = a.UploadedBy,
                uploaderName,
                uploadedAt = a.UploadedAt,
                isUploader = a.UploadedBy == currentUserId,
                canDelete = a.UploadedBy == currentUserId,
                fileAvailable,
                isImage = a.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase),
                isPdf = string.Equals(a.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase),

                // Relative API paths, so the app never builds one by hand.
                viewUrl = $"/TaskAttachments/{a.Id}/view",
                downloadUrl = $"/TaskAttachments/{a.Id}/download"
            };

        /// <summary>
        /// RFC 5987 Content-Disposition: an ASCII fallback plus the real
        /// UTF-8 name, so non-ASCII filenames survive the round trip.
        /// Quotes and control characters are stripped from both.
        /// </summary>
        private static string BuildContentDisposition(string disposition, string fileName)
        {
            var clean = TaskAttachmentStorage.CleanOriginalFileName(fileName);

            var asciiFallback = new string(clean
                .Select(ch => ch < 128 && ch != '"' && ch != '\\' ? ch : '_')
                .ToArray());

            if (asciiFallback.Length == 0)
            {
                asciiFallback = "attachment";
            }

            var encoded = Uri.EscapeDataString(clean);

            return $"{disposition}; filename=\"{asciiFallback}\"; filename*=UTF-8''{encoded}";
        }
    }
}
