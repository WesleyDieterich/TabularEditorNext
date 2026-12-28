using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Newtonsoft.Json.Linq;
using TabularEditor.TOMWrapper;

namespace TabularEditor.UIServices
{
    public sealed class OneLakeSchemaResult
    {
        public Dictionary<string, TableMetadata.DataTypeMapping> Schema { get; set; }
        public string ErrorMessage { get; set; }
        public bool Succeeded => Schema != null && string.IsNullOrEmpty(ErrorMessage);
    }

    /// <summary>
    /// Reads Delta table schema metadata from Microsoft Fabric OneLake (_delta_log)
    /// for Direct Lake on OneLake tables using ADLS Gen2 DFS REST API + MSAL Entra ID.
    /// </summary>
    public static class OneLakeDeltaSchemaReader
    {
        private const string EntraPublicClientId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";
        private const string EntraAuthority = "https://login.microsoftonline.com/organizations";
        private const string EntraRedirectUri = "http://localhost";
        private static readonly string[] StorageScopes = { "https://storage.azure.com/.default" };
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly Regex CommitFileRegex = new Regex(@"(?:^|/)(\d+)\.json$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly object TokenLock = new object();
        private static string cachedStorageToken;
        private static DateTimeOffset cachedStorageTokenExpiry = DateTimeOffset.MinValue;

        public static void ClearCachedToken()
        {
            lock (TokenLock)
            {
                cachedStorageToken = null;
                cachedStorageTokenExpiry = DateTimeOffset.MinValue;
            }
        }

        public static async Task<OneLakeSchemaResult> GetSchemaAsync(
            string oneLakeBaseUrl,
            string schemaName,
            string entityName)
        {
            if (!TryParseOneLakeUrl(oneLakeBaseUrl, out var hostBase, out var workspaceSegment, out var itemPrefix, out var parseError))
            {
                return new OneLakeSchemaResult { ErrorMessage = parseError };
            }

            if (string.IsNullOrWhiteSpace(entityName))
            {
                return new OneLakeSchemaResult { ErrorMessage = "Direct Lake EntityPartition has no EntityName configured." };
            }

            string accessToken;
            try
            {
                accessToken = await AcquireStorageTokenAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new OneLakeSchemaResult { ErrorMessage = "OneLake Entra ID authentication failed: " + ex.Message };
            }

            // Build candidate _delta_log directories (schema-enabled first, then flat Tables/{entity}/_delta_log fallback)
            var candidateDirs = BuildCandidateDeltaLogDirectories(itemPrefix, schemaName, entityName);
            string lastError = null;

            foreach (var deltaLogDir in candidateDirs)
            {
                var listResult = await ListDeltaCommitFilesAsync(hostBase, workspaceSegment, deltaLogDir, accessToken).ConfigureAwait(false);
                if (listResult.IsNotFound)
                {
                    lastError = listResult.ErrorMessage;
                    continue;
                }
                if (!string.IsNullOrEmpty(listResult.ErrorMessage))
                {
                    return new OneLakeSchemaResult { ErrorMessage = listResult.ErrorMessage };
                }

                // Scan commit JSON files from newest to oldest to find the latest metaData.schemaString
                var commitFiles = listResult.CommitFilePaths
                    .OrderByDescending(p => ExtractCommitNumber(p))
                    .ToList();

                foreach (var filePath in commitFiles)
                {
                    var contentResult = await DownloadFileTextAsync(hostBase, workspaceSegment, filePath, accessToken).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(contentResult.ErrorMessage))
                    {
                        lastError = contentResult.ErrorMessage;
                        continue;
                    }

                    if (TryExtractLatestSchemaFromDeltaLogNdJson(contentResult.Content, out var schema))
                    {
                        return new OneLakeSchemaResult { Schema = schema };
                    }
                }

                return new OneLakeSchemaResult
                {
                    ErrorMessage = $"Found Delta log at '{deltaLogDir}', but no JSON commit contained a schema definition (metadata may be compacted into a Parquet checkpoint)."
                };
            }

            return new OneLakeSchemaResult
            {
                ErrorMessage = lastError ?? $"Could not locate Delta table '{entityName}' under '{oneLakeBaseUrl}'."
            };
        }

        internal static bool TryParseOneLakeUrl(
            string oneLakeBaseUrl,
            out string hostBase,
            out string workspaceSegment,
            out string itemPrefix,
            out string errorMessage)
        {
            hostBase = null;
            workspaceSegment = null;
            itemPrefix = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(oneLakeBaseUrl))
            {
                errorMessage = "OneLake URL is empty.";
                return false;
            }

            if (!Uri.TryCreate(oneLakeBaseUrl.Trim(), UriKind.Absolute, out var uri))
            {
                errorMessage = $"Invalid OneLake URL: '{oneLakeBaseUrl}'.";
                return false;
            }

            hostBase = uri.GetLeftPart(UriPartial.Authority);
            var segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 2)
            {
                errorMessage = $"OneLake URL must include workspace and item segments: '{oneLakeBaseUrl}'.";
                return false;
            }

            workspaceSegment = segments[0];
            itemPrefix = string.Join("/", segments.Skip(1));
            return true;
        }

        internal static List<string> BuildCandidateDeltaLogDirectories(string itemPrefix, string schemaName, string entityName)
        {
            var list = new List<string>();
            var prefix = string.IsNullOrWhiteSpace(itemPrefix) ? string.Empty : itemPrefix.Trim('/') + "/";
            var entity = entityName.Trim().Trim('/');

            if (!string.IsNullOrWhiteSpace(schemaName))
            {
                var schema = schemaName.Trim().Trim('/');
                list.Add($"{prefix}Tables/{schema}/{entity}/_delta_log");
            }

            list.Add($"{prefix}Tables/{entity}/_delta_log");
            return list;
        }

        internal static bool TryExtractLatestSchemaFromDeltaLogNdJson(
            string ndjsonContent,
            out Dictionary<string, TableMetadata.DataTypeMapping> schema)
        {
            schema = null;
            if (string.IsNullOrWhiteSpace(ndjsonContent)) return false;

            string latestSchemaString = null;
            var lines = ndjsonContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] != '{') continue;

                try
                {
                    var obj = JObject.Parse(trimmed);
                    var schemaStr = obj["metaData"]?["schemaString"]?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(schemaStr))
                    {
                        latestSchemaString = schemaStr;
                    }
                }
                catch
                {
                    // Skip malformed lines
                }
            }

            if (string.IsNullOrWhiteSpace(latestSchemaString)) return false;
            return TryParseDeltaSchemaJson(latestSchemaString, out schema);
        }

        internal static bool TryParseDeltaSchemaJson(
            string schemaJson,
            out Dictionary<string, TableMetadata.DataTypeMapping> schema)
        {
            schema = null;
            if (string.IsNullOrWhiteSpace(schemaJson)) return false;

            try
            {
                var root = JObject.Parse(schemaJson);
                var fields = root["fields"] as JArray;
                if (fields == null) return false;

                var result = new Dictionary<string, TableMetadata.DataTypeMapping>(StringComparer.InvariantCultureIgnoreCase);
                foreach (var fieldToken in fields.OfType<JObject>())
                {
                    var name = fieldToken["name"]?.Value<string>();
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    var typeToken = fieldToken["type"];
                    string rawType = typeToken?.Type == JTokenType.String
                        ? typeToken.Value<string>()
                        : typeToken?["type"]?.Value<string>() ?? "string";

                    var mapped = MapDeltaTypeToTabular(rawType);
                    if (!result.ContainsKey(name))
                    {
                        result[name] = new TableMetadata.DataTypeMapping(rawType, mapped);
                    }
                }

                schema = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static DataType MapDeltaTypeToTabular(string deltaType)
        {
            if (string.IsNullOrWhiteSpace(deltaType)) return DataType.String;
            var t = deltaType.Trim().ToLowerInvariant();

            if (t.StartsWith("decimal")) return DataType.Decimal;
            if (t.StartsWith("varchar") || t.StartsWith("char")) return DataType.String;

            switch (t)
            {
                case "byte":
                case "short":
                case "integer":
                case "int":
                case "long":
                    return DataType.Int64;
                case "float":
                case "double":
                    return DataType.Double;
                case "boolean":
                    return DataType.Boolean;
                case "date":
                case "timestamp":
                case "timestamp_ntz":
                    return DataType.DateTime;
                case "binary":
                    return DataType.Binary;
                case "string":
                default:
                    return DataType.String;
            }
        }

        private static long ExtractCommitNumber(string path)
        {
            var m = CommitFileRegex.Match(path ?? string.Empty);
            if (m.Success && long.TryParse(m.Groups[1].Value, out var n)) return n;
            return -1;
        }

        private static async Task<string> AcquireStorageTokenAsync()
        {
            lock (TokenLock)
            {
                if (!string.IsNullOrWhiteSpace(cachedStorageToken) &&
                    cachedStorageTokenExpiry > DateTimeOffset.UtcNow.AddMinutes(2))
                {
                    return cachedStorageToken;
                }
            }

            var pca = PublicClientApplicationBuilder
                .Create(EntraPublicClientId)
                .WithAuthority(EntraAuthority)
                .WithRedirectUri(EntraRedirectUri)
                .Build();

            var authResult = await pca.AcquireTokenInteractive(StorageScopes)
                .WithUseEmbeddedWebView(false)
                .WithPrompt(Prompt.SelectAccount)
                .ExecuteAsync()
                .ConfigureAwait(false);

            lock (TokenLock)
            {
                cachedStorageToken = authResult.AccessToken;
                cachedStorageTokenExpiry = authResult.ExpiresOn;
            }

            return authResult.AccessToken;
        }

        private sealed class ListResult
        {
            public List<string> CommitFilePaths { get; } = new List<string>();
            public bool IsNotFound { get; set; }
            public string ErrorMessage { get; set; }
        }

        private static async Task<ListResult> ListDeltaCommitFilesAsync(
            string hostBase,
            string workspaceSegment,
            string directoryPath,
            string accessToken)
        {
            var res = new ListResult();
            var url = $"{hostBase}/{Uri.EscapeDataString(workspaceSegment)}?resource=filesystem&recursive=false&directory={Uri.EscapeDataString(directoryPath)}";

            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Headers.Add("x-ms-version", "2021-06-08");

                using (var resp = await Http.SendAsync(req).ConfigureAwait(false))
                {
                    if (resp.StatusCode == HttpStatusCode.NotFound)
                    {
                        res.IsNotFound = true;
                        res.ErrorMessage = $"Delta log path not found: '{directoryPath}'.";
                        return res;
                    }

                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                            ClearCachedToken();
                        res.ErrorMessage = $"OneLake returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) while listing '{directoryPath}'.";
                        return res;
                    }

                    try
                    {
                        var json = JObject.Parse(body);
                        var paths = json["paths"] as JArray;
                        if (paths != null)
                        {
                            foreach (var p in paths.OfType<JObject>())
                            {
                                var name = p["name"]?.Value<string>();
                                if (!string.IsNullOrWhiteSpace(name) && CommitFileRegex.IsMatch(name))
                                {
                                    res.CommitFilePaths.Add(name);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        res.ErrorMessage = "Failed to parse OneLake directory listing: " + ex.Message;
                    }
                }
            }

            return res;
        }

        private sealed class DownloadResult
        {
            public string Content { get; set; }
            public string ErrorMessage { get; set; }
        }

        private static async Task<DownloadResult> DownloadFileTextAsync(
            string hostBase,
            string workspaceSegment,
            string filePath,
            string accessToken)
        {
            var escapedPath = string.Join("/", filePath.Split('/').Select(Uri.EscapeDataString));
            var url = $"{hostBase}/{Uri.EscapeDataString(workspaceSegment)}/{escapedPath}";

            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Headers.Add("x-ms-version", "2021-06-08");

                using (var resp = await Http.SendAsync(req).ConfigureAwait(false))
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new DownloadResult
                        {
                            ErrorMessage = $"OneLake returned HTTP {(int)resp.StatusCode} while reading '{filePath}'."
                        };
                    }
                    return new DownloadResult { Content = body };
                }
            }
        }
    }
}
