using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using Microsoft.AspNetCore.Builder.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text.Json;

namespace TODOLISTAPI.Services;

/// <summary>
/// ============================================================
/// PUSH SENDER FACTORY — where Firebase credentials are read
/// ============================================================
///
/// Credentials are NEVER committed. Resolution order:
///
///   1. Firebase:CredentialsJson        (raw JSON in an env var / user-secret)
///      -> environment variable: Firebase__CredentialsJson
///   2. Firebase:CredentialsPath        (path to the service-account .json)
///      -> environment variable: Firebase__CredentialsPath
///   3. GOOGLE_APPLICATION_CREDENTIALS  (standard ADC)
///
/// If none is present the API starts normally with a DisabledPushSender.
/// That is what makes this change safe to deploy before the Firebase
/// project exists: nothing about tasks, attendance or assignment depends
/// on the sender being real.
///
/// See docs/PUSH_NOTIFICATIONS.md for the exact setup steps.
/// ============================================================
public static class PushSenderFactory
{
    public static IPushSender Create(IConfiguration configuration, ILoggerFactory loggerFactory)
    {
        var logger = loggerFactory.CreateLogger(nameof(PushSenderFactory));

        try
        {
            var projectId = configuration["Firebase:ProjectId"];
            var credentialsJson = configuration["Firebase:CredentialsJson"];
            var credentialsPath = configuration["Firebase:CredentialsPath"];

            GoogleCredential? credential = null;

            if (!string.IsNullOrWhiteSpace(credentialsJson))
            {
                // Tolerate a JSON blob that arrived with literal newlines in the
                // private key (common when pasted into a hosting dashboard).
                if (!IsValidJson(credentialsJson))
                {
                    credentialsJson = credentialsJson.Replace("\\n", "\n");
                }

                credential = GoogleCredential.FromJson(credentialsJson);
            }
            else if (!string.IsNullOrWhiteSpace(credentialsPath))
            {
                var resolved = Path.IsPathRooted(credentialsPath)
                    ? credentialsPath
                    : Path.Combine(AppContext.BaseDirectory, credentialsPath);

                if (!File.Exists(resolved) && File.Exists(credentialsPath))
                {
                    resolved = credentialsPath;
                }

                if (!File.Exists(resolved))
                {
                    logger.LogWarning(
                        "Firebase:CredentialsPath is set but no file exists at {Path}. Push notifications are DISABLED; " +
                        "the rest of the API is unaffected.", resolved);

                    return new DisabledPushSender(loggerFactory.CreateLogger<DisabledPushSender>());
                }

                credential = GoogleCredential.FromFile(resolved);
            }

            if (credential == null)
            {
                logger.LogWarning(
                    "No Firebase credentials configured (Firebase:CredentialsJson / CredentialsPath / " +
                    "GOOGLE_APPLICATION_CREDENTIALS). PUSH NOTIFICATIONS ARE DISABLED; in-app polling still works.");

                return new DisabledPushSender(loggerFactory.CreateLogger<DisabledPushSender>());
            }

            // Reuse the app if something else already created it (idempotent).
            var app = FirebaseApp.GetInstance("TODOLISTAPI") ?? FirebaseApp.Create(
                new AppOptions { Credential = credential, ProjectId = projectId },
                "TODOLISTAPI");

            logger.LogInformation(
                "Firebase Cloud Messaging ENABLED (project: {Project}).", projectId ?? "(from credentials)");

            return new FirebasePushSender(app, loggerFactory.CreateLogger<FirebasePushSender>());
        }
        catch (Exception ex)
        {
            // A broken credential must never take the API down.
            logger.LogError(ex,
                "Firebase initialisation FAILED. Push notifications are disabled; the rest of the API is unaffected.");

            return new DisabledPushSender(loggerFactory.CreateLogger<DisabledPushSender>());
        }
    }

    private static bool IsValidJson(string value)
    {
        try
        {
            using var _ = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}