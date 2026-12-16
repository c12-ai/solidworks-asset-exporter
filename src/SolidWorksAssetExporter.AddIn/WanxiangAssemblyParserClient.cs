using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using SolidWorksAssetExporter.Core;

namespace SolidWorksAssetExporter.AddIn
{
    [DataContract]
    public sealed class WanxiangAssemblyParseReceipt
    {
        [DataMember(Name = "event_id")] public string EventId { get; private set; }
        [DataMember(Name = "job_id")] public string JobId { get; private set; }
        [DataMember(Name = "accepted")] public bool Accepted { get; private set; }
    }

    public sealed class WanxiangAssemblyPreflightResult
    {
        public string PreflightId { get; internal set; }
        public string IdempotencyKey { get; internal set; }
        public string Status { get; internal set; }
        public string Verdict { get; internal set; }
        public IList<Dictionary<string, object>> Findings { get; internal set; }
        public string ErrorCode { get; internal set; }
        public string ErrorMessage { get; internal set; }
        public bool? Retryable { get; internal set; }
        public int? HttpStatusCode { get; internal set; }
        public bool Passed { get { return Status == "completed" && Verdict == "pass"; } }
    }

    public sealed class WanxiangAssemblyParserClient : IDisposable
    {
        private const string EventsPath = "/api/v1/integrations/assembly-packages/events";
        private const string PreflightsPath = "/api/v1/integrations/assembly-packages/preflights";
        private const string SchemaVersion = "wanxiang.assembly-upload/v2";
        private const string PreflightSchemaVersion = "wanxiang.assembly-preflight/v1";
        private const int MaxAttempts = 3;
        private const int MaxPreflightResponseBytes = 1024 * 1024;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
        private static readonly string[] KnownErrorCodes =
        {
            "assembly_project_required", "assembly_project_not_found", "assembly_project_ambiguous",
            "assembly_project_conflict", "notification_conflict", "source_identity_conflict"
        };

        private readonly Uri _eventsUri;
        private readonly Uri _preflightsUri;
        private readonly HttpClient _http;
        private readonly string _providerToken;

        public WanxiangAssemblyParserClient(string baseUrl, string providerToken, HttpMessageHandler handler = null)
        {
            Uri baseUri;
            if (!TryGetBaseUri(baseUrl, out baseUri))
                throw new ValidationException("解析服务地址必须为 HTTP 或 HTTPS 源地址，例如 https://wanxiang.example.com。");
            _providerToken = (providerToken ?? string.Empty).Trim();
            if (!IsValidProviderToken(_providerToken))
                throw new ValidationException("解析服务提供方令牌必须是非空且不含空白的 ASCII 字符串。");

            _eventsUri = new Uri(baseUri, EventsPath);
            _preflightsUri = new Uri(baseUri, PreflightsPath);
            _http = new HttpClient(handler ?? new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            }, true)
            {
                Timeout = RequestTimeout,
                MaxResponseContentBufferSize = 64 * 1024
            };
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _providerToken);
        }

        public static bool IsValidBaseUrl(string baseUrl)
        {
            Uri ignored;
            return TryGetBaseUri(baseUrl, out ignored);
        }

        public static bool IsValidProviderToken(string providerToken)
        {
            var token = (providerToken ?? string.Empty).Trim();
            return token.Length > 0 && !token.Any(character => character < '!' || character > '~');
        }

        public WanxiangAssemblyParseReceipt Notify(string assemblyUuid, int assemblyVersion,
            string exportReportSha256, string projectCode, string projectName)
        {
            Guid uuid;
            if (!Guid.TryParseExact(assemblyUuid, "D", out uuid) || assemblyVersion < 1)
                throw new ValidationException("解析通知需要装配包 UUID 和正整数版本。");
            if (exportReportSha256 == null || exportReportSha256.Length != 64 ||
                exportReportSha256.Any(character => !(character >= '0' && character <= '9') && !(character >= 'a' && character <= 'f')))
                throw new ValidationException("解析通知需要已上传导出报告的 64 位小写 SHA-256 摘要。");

            var hasCode = !string.IsNullOrWhiteSpace(projectCode);
            var hasName = !string.IsNullOrWhiteSpace(projectName);
            if (hasCode == hasName)
                throw new ValidationException("解析通知需要填写一个现有项目的编号或名称。");
            var projectValue = hasCode ? projectCode : projectName.Trim();
            var canonicalUuid = uuid.ToString("D");
            // Preserve exact project text because a project code is case-sensitive.
            var eventSeed = SchemaVersion + "|" + Canonical.Join(canonicalUuid,
                assemblyVersion.ToString(CultureInfo.InvariantCulture), exportReportSha256, hasCode ? "code" : "name") + projectValue;
            var notification = new UploadEvent
            {
                SchemaVersion = SchemaVersion,
                EventId = Uuid5.Create(IdentityService.UrlNamespace, eventSeed).ToString("D"),
                AssemblyUuid = canonicalUuid,
                AssemblyVersion = assemblyVersion,
                ExportReportSha256 = exportReportSha256,
                Project = hasCode ? new ProjectSelector { Code = projectValue } : new ProjectSelector { Name = projectValue }
            };

            byte[] payload;
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(UploadEvent)).WriteObject(stream, notification);
                payload = stream.ToArray();
            }
            if (payload.Length > 4096) throw new ValidationException("解析通知的请求体超过 4096 字节，请使用较短的项目编号。");

            string failure = null;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                var delay = TimeSpan.FromMilliseconds(250 * attempt);
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Post, _eventsUri))
                    {
                        request.Content = new ByteArrayContent(payload);
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                        using (var response = _http.SendAsync(request, HttpCompletionOption.ResponseContentRead).GetAwaiter().GetResult())
                        {
                            var body = response.Content == null ? new byte[0] : response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                            var status = (int)response.StatusCode;
                            if (response.StatusCode == HttpStatusCode.Accepted)
                            {
                                var receipt = ReadReceipt(body, notification.EventId);
                                if (receipt != null) return receipt;
                                failure = "解析服务返回 HTTP 202，但回执缺少有效的任务编号或事件编号。";
                            }
                            else
                            {
                                failure = FormatHttpError(status, Encoding.UTF8.GetString(body));
                                if (status != 408 && status != 429 && (status < 500 || status > 599)) break;
                                var retryAfter = response.Headers.RetryAfter;
                                if (retryAfter != null)
                                {
                                    var wait = retryAfter.Delta ?? (retryAfter.Date.GetValueOrDefault() - DateTimeOffset.UtcNow);
                                    if (wait > TimeSpan.FromSeconds(3)) break;
                                    if (wait > delay) delay = wait;
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { failure = "解析服务请求超时。"; }
                catch (HttpRequestException) { failure = "连接解析服务失败，请检查服务地址及网络。"; }
                catch (IOException) { failure = "解析服务连接中断。"; }

                if (attempt < MaxAttempts) Thread.Sleep(delay);
            }
            throw new ValidationException(failure + " 事件编号 " + notification.EventId + "。");
        }

        // Partition pending results by destination. Never persist the provider credential.
        // Send only the stage and a controlled cause. Exception text can contain paths or response bodies.
        internal static string UploadFailureCode(Exception error, bool asset)
        {
            var stage = asset ? "nas_asset_" : "nas_assembly_";
            var service = error as WanxiangDataServiceException;
            if (service != null) return stage + "http_" + ((int)service.StatusCode).ToString(CultureInfo.InvariantCulture);
            if (error is TimeoutException || error is System.Threading.Tasks.TaskCanceledException)
                return stage + "timeout";
            if (error is HttpRequestException || error is WebException) return stage + "network";
            if (error is InvalidDataException || (!asset && error is ValidationException)) return stage + "unconfirmed";
            if (error is ValidationException || error is FileNotFoundException || error is DirectoryNotFoundException)
                return stage + "local_input";
            return stage + "failed";
        }

        internal void ReportUpload(string uuid, int version, string projectCode, string operation, bool success,
            Action<string> progress, string queueRoot = null, Exception failure = null, bool asset = false)
        {
            try
            {
                var message = new Dictionary<string, object>
                {
                    { "operation_id", operation }, { "event_id", Guid.NewGuid().ToString("D") },
                    { "project", new { code = projectCode } }, { "assembly_uuid", uuid },
                    { "assembly_version", version }, { "status", success ? "succeeded" : "failed" },
                    { "occurred_at", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) }
                };
                if (!success)
                {
                    message.Add("error_code", UploadFailureCode(failure, asset));
                    message.Add("summary", asset ? "资产发布未成功。" : "装配包上传未成功。");
                }
                var body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(message));
                var directory = UploadQueue(queueRoot);
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, operation + ".json");
                File.WriteAllBytes(path + ".tmp", body);
                File.Move(path + ".tmp", path);
                if (!SendUploadResult(path))
                    progress("上传结果已保留，稍后重试上报。");
            }
            catch (Exception)
            {
                progress("无法保存或上报上传结果，请检查网络及本地存储。");
            }
        }

        private string UploadQueue(string root)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(_eventsUri.AbsoluteUri)))
                return Path.Combine(root ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SolidWorksAssetExporter", "upload-results", FileHash.Sha256(stream));
        }

        internal void RetryUploads(Action<string> progress, string queueRoot = null)
        {
            try
            {
                var directory = UploadQueue(queueRoot);
                if (!Directory.Exists(directory)) return;
                foreach (var path in Directory.EnumerateFiles(directory, "*.json").Take(5))
                    if (!SendUploadResult(path)) break;
            }
            catch (Exception) { progress("历史上传结果补报未完成。"); }
        }

        private bool SendUploadResult(string path)
        {
            var target = new Uri(_eventsUri, "upload-results");
            var payload = File.ReadAllBytes(path);
            var response = SendPreflight(HttpMethod.Post, target, payload, null, TimeSpan.FromSeconds(3));
            if (response.StatusCode != 200 && response.StatusCode != 201) return false;
            var expected = ReadString(ReadPreflightJson(payload), "event_id");
            if (expected == null || expected != ReadString(ReadPreflightJson(response.Body), "event_id")) return false;
            File.Delete(path);
            return true;
        }

        public void Dispose() { _http.Dispose(); }

        public WanxiangAssemblyPreflightResult Preflight(string assemblyUuid, int assemblyVersion,
            string exportReportSha256, string projectCode, Action<string> progress = null, string idempotencyKey = null)
        {
            return Preflight(assemblyUuid, assemblyVersion, exportReportSha256, projectCode, progress, idempotencyKey,
                TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2));
        }

        internal WanxiangAssemblyPreflightResult Preflight(string assemblyUuid, int assemblyVersion,
            string exportReportSha256, string projectCode, Action<string> progress, string idempotencyKey,
            TimeSpan pollInterval, TimeSpan pollTimeout, CandidateFiles files = null)
        {
            Guid uuid, requestedKey;
            if (!Guid.TryParseExact(assemblyUuid, "D", out uuid) || assemblyVersion < 1)
                throw new ValidationException("万象预检需要装配包 UUID 和正整数版本。");
            if (exportReportSha256 == null || exportReportSha256.Length != 64 ||
                exportReportSha256.Any(character => !(character >= '0' && character <= '9') && !(character >= 'a' && character <= 'f')))
                throw new ValidationException("万象预检需要已上传导出报告的 64 位小写 SHA-256 摘要。");
            if (string.IsNullOrWhiteSpace(projectCode) || projectCode.Any(char.IsControl))
                throw new ValidationException("万象预检需要现有项目的准确编号。");
            if (idempotencyKey != null && !Guid.TryParseExact(idempotencyKey, "D", out requestedKey))
                throw new ValidationException("万象预检的 Idempotency-Key 必须是 UUID。");
            if (pollInterval < TimeSpan.Zero || pollTimeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException("pollTimeout", "Preflight polling must have a positive timeout.");

            var result = new WanxiangAssemblyPreflightResult
            {
                IdempotencyKey = idempotencyKey ?? Guid.NewGuid().ToString("D"),
                Findings = new List<Dictionary<string, object>>()
            };
            var submission = new PreflightRequest
            {
                Files = files,
                SchemaVersion = PreflightSchemaVersion,
                AssemblyUuid = uuid.ToString("D"),
                AssemblyVersion = assemblyVersion,
                ExportReportSha256 = exportReportSha256,
                Project = new ProjectSelector { Code = projectCode }
            };
            byte[] payload;
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(PreflightRequest)).WriteObject(stream, submission);
                payload = stream.ToArray();
            }
            if (files == null && payload.Length > 4096) throw new ValidationException("万象预检的请求体超过 4096 字节。");

            ReportPreflight(progress, "正在提交万象装配包预检。");
            var response = SubmitPreflight(payload, result.IdempotencyKey, files != null);
            if (response.StatusCode != (int)HttpStatusCode.Accepted)
                return PreflightError(result, response);
            result.HttpStatusCode = response.StatusCode;
            var receipt = ReadPreflightJson(response.Body);
            var preflightId = ReadString(receipt, "preflight_id");
            Uri statusUri;
            if (string.IsNullOrWhiteSpace(preflightId) || preflightId.Any(char.IsControl) || preflightId.Contains(_providerToken) ||
                !TryGetPreflightStatusUri(ReadString(receipt, "status_url"), out statusUri))
                return PreflightError(result, "preflight_invalid_receipt", false, "HTTP 202 回执缺少有效的预检编号或同源状态地址。");
            result.PreflightId = preflightId;

            ReportPreflight(progress, "万象已接收装配包自查（HTTP 202），正在等待结果。");
            return PollPreflight(statusUri, result, pollInterval, pollTimeout);
        }

        private PreflightHttpResult SubmitPreflight(byte[] payload, string key, bool local)
        {
            PreflightHttpResult response = null;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                response = SendPreflight(HttpMethod.Post, local ? new Uri(_preflightsUri, PreflightsPath + "/candidate") : _preflightsUri, payload, key, RequestTimeout);
                if (attempt == MaxAttempts || !response.IsRetryable) break;
                var delay = TimeSpan.FromMilliseconds(250 * attempt);
                if (response.RetryAfter > TimeSpan.FromSeconds(3)) break;
                if (response.RetryAfter > delay) delay = response.RetryAfter.Value;
                Thread.Sleep(delay);
            }
            return response;
        }

        private WanxiangAssemblyPreflightResult PollPreflight(Uri statusUri, WanxiangAssemblyPreflightResult result,
            TimeSpan interval, TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < timeout)
            {
                var remaining = timeout - clock.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                var response = SendPreflight(HttpMethod.Get, statusUri, null, null, remaining);
                result.HttpStatusCode = response.StatusCode;
                if (response.StatusCode == (int)HttpStatusCode.OK)
                {
                    var status = ReadPreflightJson(response.Body);
                    var state = ReadString(status, "status");
                    var reportedId = ReadString(status, "preflight_id");
                    if (reportedId != null && reportedId != result.PreflightId)
                        return PreflightError(result, "preflight_invalid_status", false, "万象返回了其他预检任务的状态。");
                    if (state == "completed") return ReadPreflightReport(result, ReadObject(status, "report"));
                    if (state == "failed")
                        return ReadPreflightFailure(result, ReadObject(status, "error"), "preflight_failed", false,
                            "万象服务未完成装配包预检。");
                    if (state != "queued" && state != "running")
                        return PreflightError(result, "preflight_invalid_status", false, "万象返回了无法识别的预检状态。");
                }
                else if (!response.IsRetryable) return PreflightError(result, response);

                var wait = response.RetryAfter > interval ? response.RetryAfter.Value : interval;
                remaining = timeout - clock.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                Thread.Sleep(wait < remaining ? wait : remaining);
            }
            return PreflightError(result, "preflight_poll_timeout", true, "等待万象预检结果超时，可使用同一幂等键重新查询。");
        }

        private WanxiangAssemblyPreflightResult ReadPreflightReport(WanxiangAssemblyPreflightResult result,
            Dictionary<string, object> report)
        {
            var verdict = ReadString(report, "verdict");
            var rawFindings = ReadValue(report, "findings");
            var findings = rawFindings == null ? new object[0] : rawFindings as object[];
            if ((verdict != "pass" && verdict != "reject" && verdict != "needs_review") ||
                findings == null || findings.Any(finding => !(finding is Dictionary<string, object>)))
                return PreflightError(result, "preflight_invalid_report", false, "万象预检完成，但返回的判定或发现列表无效。");

            result.Status = "completed";
            result.Verdict = verdict;
            result.Findings = findings.Select(finding => (Dictionary<string, object>)RedactPreflightValue(finding)).ToList();
            return result;
        }

        private PreflightHttpResult SendPreflight(HttpMethod method, Uri uri, byte[] payload, string key, TimeSpan remaining)
        {
            using (var timeout = new CancellationTokenSource(remaining < RequestTimeout ? remaining : RequestTimeout))
            using (var request = new HttpRequestMessage(method, uri))
            {
                if (payload != null)
                {
                    if (key != null) request.Headers.Add("Idempotency-Key", key);
                    request.Content = new ByteArrayContent(payload);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                try
                {
                    using (var response = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).GetAwaiter().GetResult())
                    {
                        var status = (int)response.StatusCode;
                        var retry = response.Headers.RetryAfter;
                        return new PreflightHttpResult
                        {
                            StatusCode = status,
                            IsRetryable = status == 408 || status == 429 || (status >= 500 && status <= 599),
                            RetryAfter = retry == null ? (TimeSpan?)null : retry.Delta ?? (retry.Date.GetValueOrDefault() - DateTimeOffset.UtcNow),
                            Body = ReadPreflightBody(response.Content, timeout.Token)
                        };
                    }
                }
                catch (OperationCanceledException) { return PreflightHttpResult.TransportFailure("preflight_request_timeout", "万象预检请求超时。", true); }
                catch (InvalidDataException) { return PreflightHttpResult.TransportFailure("preflight_response_too_large", "万象预检回执超过大小限制。", false); }
                catch (HttpRequestException) { return PreflightConnectionFailure(timeout, "连接万象预检服务失败。"); }
                catch (IOException) { return PreflightConnectionFailure(timeout, "万象预检连接中断。"); }
                catch (ObjectDisposedException)
                {
                    if (!timeout.IsCancellationRequested) throw;
                    return PreflightConnectionFailure(timeout, null);
                }
            }
        }

        private static PreflightHttpResult PreflightConnectionFailure(CancellationTokenSource timeout, string message)
        {
            return timeout.IsCancellationRequested
                ? PreflightHttpResult.TransportFailure("preflight_request_timeout", "万象预检请求超时。", true)
                : PreflightHttpResult.TransportFailure("preflight_connection_error", message, true);
        }

        private static byte[] ReadPreflightBody(HttpContent content, CancellationToken token)
        {
            if (content == null) return new byte[0];
            if (content.Headers.ContentLength > MaxPreflightResponseBytes) throw new InvalidDataException();
            using (var source = content.ReadAsStreamAsync().GetAwaiter().GetResult())
            using (token.Register(delegate { try { source.Dispose(); } catch (IOException) { } }))
            using (var copy = new MemoryStream())
            {
                var buffer = new byte[8192];
                int count;
                while ((count = source.ReadAsync(buffer, 0, buffer.Length, token).GetAwaiter().GetResult()) != 0)
                {
                    if (copy.Length + count > MaxPreflightResponseBytes) throw new InvalidDataException();
                    copy.Write(buffer, 0, count);
                }
                token.ThrowIfCancellationRequested();
                return copy.ToArray();
            }
        }

        private bool TryGetPreflightStatusUri(string value, out Uri uri)
        {
            uri = null;
            return !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) &&
                Uri.TryCreate(new Uri(_preflightsUri.GetLeftPart(UriPartial.Authority) + "/"), value, out uri) &&
                uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
                string.Equals(uri.Scheme, _preflightsUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(uri.IdnHost, _preflightsUri.IdnHost, StringComparison.OrdinalIgnoreCase) && uri.Port == _preflightsUri.Port;
        }

        private WanxiangAssemblyPreflightResult PreflightError(WanxiangAssemblyPreflightResult result, PreflightHttpResult response)
        {
            result.HttpStatusCode = response.StatusCode;
            if (!response.StatusCode.HasValue)
                return PreflightError(result, response.ErrorCode, response.IsRetryable, response.ErrorMessage);
            var status = response.StatusCode.Value;
            var message = "万象预检返回 HTTP " + status.ToString(CultureInfo.InvariantCulture) + "。";
            if (status == 401 || status == 403) message += "请检查解析服务提供方令牌。";
            var body = ReadPreflightJson(response.Body);
            return ReadPreflightFailure(result, ReadObject(body, "error") ?? ReadObject(body, "detail"),
                "preflight_http_error", response.IsRetryable, message);
        }

        private WanxiangAssemblyPreflightResult ReadPreflightFailure(WanxiangAssemblyPreflightResult result,
            Dictionary<string, object> failure, string defaultCode, bool retryable, string message)
        {
            return PreflightError(result, SafeResponseText(ReadString(failure, "code")) ?? defaultCode,
                ReadValue(failure, "retryable") as bool? ?? retryable,
                SafeResponseText(ReadString(failure, "message")) ?? message);
        }

        private static WanxiangAssemblyPreflightResult PreflightError(WanxiangAssemblyPreflightResult result,
            string code, bool retryable, string message)
        {
            result.Status = "failed";
            result.ErrorCode = code;
            result.Retryable = retryable;
            result.ErrorMessage = message;
            return result;
        }

        private static Dictionary<string, object> ReadPreflightJson(byte[] body)
        {
            if (body == null || body.Length == 0) return null;
            try
            {
                return new JavaScriptSerializer { RecursionLimit = 32, MaxJsonLength = MaxPreflightResponseBytes }
                    .DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        private static object ReadValue(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        private static string ReadString(Dictionary<string, object> data, string key) { return ReadValue(data, key) as string; }
        private static Dictionary<string, object> ReadObject(Dictionary<string, object> data, string key)
        { return ReadValue(data, key) as Dictionary<string, object>; }

        private string SafeResponseText(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value.Replace(_providerToken, "[已隐藏]");
        }

        private object RedactPreflightValue(object value)
        {
            var fields = value as Dictionary<string, object>;
            if (fields != null)
            {
                var sanitized = new Dictionary<string, object>();
                foreach (var field in fields) sanitized[field.Key.Replace(_providerToken, "[已隐藏]")] = RedactPreflightValue(field.Value);
                return sanitized;
            }
            var items = value as object[];
            if (items != null) return items.Select(RedactPreflightValue).ToArray();
            var text = value as string;
            return text == null ? value : text.Replace(_providerToken, "[已隐藏]");
        }

        private static void ReportPreflight(Action<string> progress, string message)
        {
            if (progress == null) return;
            try { progress(message); }
            catch { }
        }

        private sealed class PreflightHttpResult
        {
            public int? StatusCode { get; set; }
            public byte[] Body { get; set; }
            public string ErrorCode { get; set; }
            public string ErrorMessage { get; set; }
            public bool IsRetryable { get; set; }
            public TimeSpan? RetryAfter { get; set; }

            public static PreflightHttpResult TransportFailure(string code, string message, bool retryable)
            {
                return new PreflightHttpResult { ErrorCode = code, ErrorMessage = message, IsRetryable = retryable };
            }
        }

        private static bool TryGetBaseUri(string baseUrl, out Uri parsed)
        {
            return Uri.TryCreate((baseUrl ?? string.Empty).Trim(), UriKind.Absolute, out parsed) &&
                (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) && parsed.Host.Length > 0 &&
                parsed.UserInfo.Length == 0 && parsed.Query.Length == 0 && parsed.Fragment.Length == 0 && parsed.AbsolutePath == "/";
        }

        private WanxiangAssemblyParseReceipt ReadReceipt(byte[] body, string eventId)
        {
            if (body.Length == 0) return null;
            WanxiangAssemblyParseReceipt receipt;
            try
            {
                using (var stream = new MemoryStream(body))
                    receipt = (WanxiangAssemblyParseReceipt)new DataContractJsonSerializer(typeof(WanxiangAssemblyParseReceipt)).ReadObject(stream);
            }
            catch (SerializationException) { return null; }
            if (receipt == null || !receipt.Accepted || receipt.EventId != eventId || string.IsNullOrWhiteSpace(receipt.JobId) ||
                receipt.JobId.Any(char.IsControl) || receipt.JobId.Contains(_providerToken))
                return null;
            return receipt;
        }

        private static string FormatHttpError(int status, string body)
        {
            var code = KnownErrorCodes.FirstOrDefault(value => body.IndexOf("\"" + value + "\"", StringComparison.Ordinal) >= 0);
            return "解析服务返回 HTTP " + status.ToString(CultureInfo.InvariantCulture) +
                (code == null ? "。" : "（" + code + "）。") +
                (status == 401 || status == 403 ? "请检查解析服务提供方令牌。" : string.Empty);
        }

        [DataContract]
        private sealed class UploadEvent
        {
            [DataMember(Name = "schema_version")] public string SchemaVersion { get; set; }
            [DataMember(Name = "event_id")] public string EventId { get; set; }
            [DataMember(Name = "assembly_uuid")] public string AssemblyUuid { get; set; }
            [DataMember(Name = "assembly_version")] public int AssemblyVersion { get; set; }
            [DataMember(Name = "export_report_sha256")] public string ExportReportSha256 { get; set; }
            [DataMember(Name = "project")] public ProjectSelector Project { get; set; }
        }

        [DataContract]
        internal sealed class CandidateFiles
        {
            [DataMember(Name = "export_report")] public string Report { get; set; }
            [DataMember(Name = "assembly_xml")] public string Xml { get; set; }
            [DataMember(Name = "assembly_relations")] public string Relations { get; set; }
        }

        [DataContract]
        private sealed class PreflightRequest
        {
            [DataMember(Name = "files", EmitDefaultValue = false)] public CandidateFiles Files { get; set; }
            [DataMember(Name = "schema_version")] public string SchemaVersion { get; set; }
            [DataMember(Name = "assembly_uuid")] public string AssemblyUuid { get; set; }
            [DataMember(Name = "assembly_version")] public int AssemblyVersion { get; set; }
            [DataMember(Name = "export_report_sha256")] public string ExportReportSha256 { get; set; }
            [DataMember(Name = "project")] public ProjectSelector Project { get; set; }
        }

        [DataContract]
        private sealed class ProjectSelector
        {
            [DataMember(Name = "code", EmitDefaultValue = false)] public string Code { get; set; }
            [DataMember(Name = "name", EmitDefaultValue = false)] public string Name { get; set; }
        }
    }
}
