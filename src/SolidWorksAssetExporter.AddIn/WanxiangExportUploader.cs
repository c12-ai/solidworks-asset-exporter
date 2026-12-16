using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using SolidWorksAssetExporter.Core;

namespace SolidWorksAssetExporter.AddIn
{
    public sealed class WanxiangUploadCompletion
    {
        public int AssetDirectoriesUploaded { get; set; }
        public int AssetVersionsRegistered { get; set; }
        public int AssetVersionsAlreadyRegistered { get; set; }
        public int FilesExtracted { get; set; }
        public long BytesWritten { get; set; }
        public string RemoteProjectDirectory { get; set; }
        public string RemoteRegistryPath { get; set; }
        public string UploadLogPath { get; set; }
        public WanxiangAssemblyPreflightResult AssemblyPreflight { get; set; }
        public string AssemblyPreflightError { get; set; }
        public string AssemblyParseEventId { get; set; }
        public string AssemblyParseJobId { get; set; }
        public string AssemblyParseError { get; set; }
    }

    public sealed class WanxiangExportUploader
    {
        public WanxiangUploadCompletion Upload(ExportCompletion localExport, ExporterSettings settings)
        {
            return Upload(localExport, settings, null);
        }

        public WanxiangUploadCompletion Upload(ExportCompletion localExport, ExporterSettings settings,
            Action<string> progress)
        {
            if (localExport == null) throw new ArgumentNullException("localExport");
            if (settings == null) throw new ArgumentNullException("settings");
            settings.Validate();
            if (!settings.UploadAfterExport) throw new ValidationException("当前设置未启用导出后上传。");

            var log = WanxiangUploadLog.Create();
            log.Write("SESSION START base_url=" + settings.WanxiangBaseUrl + " export_project=" +
                settings.ExportProject.ToString() + " save_registry_locally=" +
                settings.SaveRegistryLocally.ToString());
            try
            {
                using (var client = new WanxiangDataClient(settings.WanxiangBaseUrl,
                    settings.WanxiangApiKey, log.Write))
                {
                    var completion = UploadCore(client, localExport, settings, progress, log, null);
                    completion.UploadLogPath = log.Path;
                    log.Write("SESSION COMPLETE assets=" + completion.AssetDirectoriesUploaded.ToString(
                        CultureInfo.InvariantCulture) + " new=" + completion.AssetVersionsRegistered.ToString(
                        CultureInfo.InvariantCulture) + " reused=" +
                        completion.AssetVersionsAlreadyRegistered.ToString(CultureInfo.InvariantCulture) +
                        " project=" + (completion.RemoteProjectDirectory ?? "<disabled>"));
                    return completion;
                }
            }
            catch (Exception ex)
            {
                log.Write("SESSION FAILED exception=" + ex.GetType().Name + " message=" +
                    WanxiangUploadLog.SummarizeResponse(ex.Message));
                Report(progress, null, "Wanxiang 上传失败；详细信息已写入上传日志。");
                throw;
            }
        }

        public WanxiangUploadCompletion Upload(WanxiangDataClient client, ExportCompletion localExport, ExporterSettings settings)
        {
            return Upload(client, localExport, settings, null);
        }

        public WanxiangUploadCompletion Upload(WanxiangDataClient client, ExportCompletion localExport,
            ExporterSettings settings, Action<string> progress)
        {
            return Upload(client, localExport, settings, progress, null);
        }

        internal WanxiangUploadCompletion Upload(WanxiangDataClient client, ExportCompletion localExport,
            ExporterSettings settings, Action<string> progress, HttpMessageHandler parserHandler)
        {
            if (localExport == null) throw new ArgumentNullException("localExport");
            if (settings == null) throw new ArgumentNullException("settings");
            settings.Validate();
            if (!settings.UploadAfterExport) throw new ValidationException("当前设置未启用导出后上传。");
            return UploadCore(client, localExport, settings, progress, null, parserHandler);
        }

        private WanxiangUploadCompletion UploadCore(WanxiangDataClient client, ExportCompletion localExport,
            ExporterSettings settings, Action<string> progress, WanxiangUploadLog log, HttpMessageHandler parserHandler)
        {
            if (client == null) throw new ArgumentNullException("client");
            var completion = new WanxiangUploadCompletion();
            var operation = Guid.NewGuid().ToString("D");
            var remoteRegistry = WanxiangRemoteLayout.AssetRegistryEndpoint;
            var downloadedRegistry = Path.Combine(Path.GetTempPath(), "wanxiang-registry-" +
                Guid.NewGuid().ToString("N") + ".json");

            try
            {
                var assetDirectories = new HashSet<string>((localExport.AssetDirectories ?? new List<string>())
                    .Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
                var registrations = (localExport.AssetRegistrations ?? new List<AssetRegistration>())
                    .GroupBy(value => value.AssetId, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First()).OrderBy(value => value.AssetId,
                        StringComparer.OrdinalIgnoreCase).ToList();
                if (assetDirectories.Count != registrations.Count)
                    throw new ValidationException("本地 Asset 目录与待发布版本数量不一致，拒绝上传不完整批次。");
                Report(progress, log, "准备上传 " + registrations.Count.ToString(CultureInfo.InvariantCulture) +
                    " 个 Asset" + (settings.ExportProject ? " 和 1 个 Wanxiang assembly_package。" : "；本次不上传 assembly_package。"));
                try
                {
                    for (var index = 0; index < registrations.Count; index++)
                    {
                        var registration = registrations[index];
                        var directory = Path.GetFullPath(Path.Combine(settings.AssetLibraryRoot,
                            registration.Uuid, "v" + registration.Version.ToString(CultureInfo.InvariantCulture)));
                        if (!assetDirectories.Contains(directory))
                            throw new ValidationException("待发布 Asset 缺少对应的本地版本目录：" +
                                registration.AssetId);
                        var ordinal = (index + 1).ToString(CultureInfo.InvariantCulture) + "/" +
                            registrations.Count.ToString(CultureInfo.InvariantCulture);
                        Report(progress, log, "正在上传 Asset " + ordinal + "：" + registration.AssetId);
                        var published = client.PublishAssetVersion(directory, registration.Uuid,
                            registration.Version, registration.ContentFingerprint, registration.Name);
                        completion.AssetDirectoriesUploaded++;
                        if (published.Status == "registered") completion.AssetVersionsRegistered++;
                        else completion.AssetVersionsAlreadyRegistered++;
                        Report(progress, log, "Asset " + ordinal + " 已收到 HTTP " +
                            published.HttpStatusCode.ToString(CultureInfo.InvariantCulture) + "（" +
                            published.Status + "）：" + registration.AssetId);
                    }
                }
                catch (Exception error)
                {
                    if (settings.ExportProject)
                        ReportAssetFailure(localExport, settings, operation, progress, log, parserHandler, error);
                    throw;
                }

                if (settings.ExportProject)
                {
                    UploadProject(client, localExport, settings, completion, progress, log, parserHandler, operation);
                }

                if (settings.SaveRegistryLocally)
                {
                    Report(progress, log, "正在读取发布后的 Wanxiang 注册表并保存本地副本...");
                    client.DownloadAssetRegistry(downloadedRegistry);
                    AssetRegistryStore.ReplaceFromFile(settings.AssetLibraryRoot, downloadedRegistry);
                    Report(progress, log, "Wanxiang 注册表本地副本已更新。");
                }
                completion.RemoteRegistryPath = remoteRegistry;
                if (!string.IsNullOrEmpty(completion.AssemblyPreflightError) ||
                    completion.AssemblyPreflight != null && !completion.AssemblyPreflight.Passed)
                    Report(progress, log, "对象已就绪，装配包自查未通过，装配包未上传。");
                else
                    Report(progress, log, string.IsNullOrEmpty(completion.AssemblyParseError)
                        ? "Wanxiang 上传完成：全部服务器响应均已收到并通过校验。"
                        : "Wanxiang 上传完成，解析通知提交失败。");
                return completion;
            }
            finally
            {
                if (File.Exists(downloadedRegistry)) File.Delete(downloadedRegistry);
            }
        }

        private static void ReportAssetFailure(ExportCompletion local, ExporterSettings settings, string operation,
            Action<string> progress, WanxiangUploadLog log, HttpMessageHandler handler, Exception error)
        {
            try
            {
                settings.ValidateAssemblyParser();
                var report = JsonFile.Read<ExportReport>(Path.Combine(local.ProjectDirectory, "export-report.json"));
                using (var parser = new WanxiangAssemblyParserClient(settings.AssemblyParserBaseUrl,
                    settings.AssemblyParserProviderToken, handler))
                    parser.ReportUpload(report.AssemblyUuid, report.AssemblyVersion, settings.AssemblyParserProjectCode,
                        operation, false, message => Report(progress, log, message), failure: error, asset: true);
            }
            catch (Exception)
            {
                if (log != null) log.Write("无法上报对象上传失败，请核对装配信息和自查配置。");
            }
        }

        private static void UploadProject(WanxiangDataClient client, ExportCompletion local, ExporterSettings settings,
            WanxiangUploadCompletion completion, Action<string> progress, WanxiangUploadLog log, HttpMessageHandler handler, string operation)
        {
            try
            {
                settings.ValidateAssemblyParser();
                if (string.IsNullOrWhiteSpace(local.ProjectDirectory))
                    throw new ValidationException("本地导出结果缺少装配包目录。");
                var report = JsonFile.Read<ExportReport>(Path.Combine(local.ProjectDirectory, "export-report.json"));
                ProjectReportValidator.Inspect(local.ProjectDirectory, report.AssemblyUuid, report.AssemblyVersion, report.ContentFingerprint);
                var relative = PathPolicy.RelativeTo(settings.ProjectExportRoot, local.ProjectDirectory).Replace('\\', '/');
                var expected = report.AssemblyUuid + "/v" + report.AssemblyVersion.ToString(CultureInfo.InvariantCulture);
                if (relative != expected) throw new ValidationException("装配包目录与报告中的编号或版本不符。");
                var remote = WanxiangRemotePath.Combine(WanxiangRemoteLayout.AssemblyPackage, relative);
                using (var parser = new WanxiangAssemblyParserClient(settings.AssemblyParserBaseUrl,
                    settings.AssemblyParserProviderToken, handler))
                {
                    Action<string> update = message => Report(progress, log, message);
                    parser.RetryUploads(update);
                    WanxiangDirectoryUploadResult uploaded;
                    try
                    {
                        uploaded = client.UploadDirectory(local.ProjectDirectory, remote, update, (packed, digest, files) =>
                        {
                            if (packed.AssemblyUuid != report.AssemblyUuid || packed.AssemblyVersion != report.AssemblyVersion)
                                throw new ValidationException("装配包在打包期间发生变化，请重新导出。");
                            var check = parser.Preflight(packed.AssemblyUuid, packed.AssemblyVersion, digest,
                                settings.AssemblyParserProjectCode, update, null, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2), files);
                            completion.AssemblyPreflight = check;
                            update("装配包自查 " + (check.Verdict ?? check.Status) + " " + check.PreflightId + " " + check.ErrorMessage);
                            return check.Passed;
                        });
                    }
                    catch (Exception error)
                    {
                        if (completion.AssemblyPreflight != null && completion.AssemblyPreflight.Passed)
                            parser.ReportUpload(report.AssemblyUuid, report.AssemblyVersion, settings.AssemblyParserProjectCode,
                                operation, false, update, failure: error);
                        throw;
                    }
                    if (uploaded == null) return;
                    completion.FilesExtracted += uploaded.FilesExtracted;
                    completion.BytesWritten += uploaded.BytesWritten;
                    completion.RemoteProjectDirectory = remote;
                    parser.ReportUpload(report.AssemblyUuid, report.AssemblyVersion, settings.AssemblyParserProjectCode,
                        operation, true, update);
                    if (!settings.NotifyAssemblyParser) return;
                    update("装配包上传完成，正在提交解析任务...");
                    var receipt = parser.Notify(report.AssemblyUuid, report.AssemblyVersion, uploaded.ExportReportSha256,
                        settings.AssemblyParserProjectCode, null);
                    completion.AssemblyParseEventId = receipt.EventId;
                    completion.AssemblyParseJobId = receipt.JobId;
                    Report(progress, log, "万象已接收解析任务（HTTP 202）。任务 ID " + receipt.JobId + "，事件 ID " + receipt.EventId + "。");
                }
            }
            catch (ValidationException ex)
            {
                if (completion.AssemblyPreflight != null && completion.RemoteProjectDirectory == null) throw;
                if (completion.AssemblyPreflight == null)
                {
                    completion.AssemblyPreflightError = ex.Message;
                    if (log != null) log.Write("ASSEMBLY PREFLIGHT FAILED " + WanxiangUploadLog.SummarizeResponse(ex.Message));
                }
                else
                {
                    completion.AssemblyParseError = ex.Message;
                    if (log != null) log.Write("ASSEMBLY PARSER NOTIFICATION FAILED " + WanxiangUploadLog.SummarizeResponse(ex.Message));
                }
            }
        }

        internal static object PreflightUploadedAssembly(ExporterSettings settings, string assemblyUuid,
            int assemblyVersion, string projectCode, string idempotencyKey)
        {
            Guid uuid;
            if (!Guid.TryParseExact(assemblyUuid, "D", out uuid) || assemblyVersion < 1)
                throw new ValidationException("装配包自查需要装配包 UUID 和正整数版本。");
            settings.ValidateWanxiang();
            settings.ValidateAssemblyPreflight(projectCode);
            var canonicalUuid = uuid.ToString("D");
            var remoteProject = WanxiangRemotePath.Combine(WanxiangRemoteLayout.AssemblyPackage,
                canonicalUuid, "v" + assemblyVersion.ToString(CultureInfo.InvariantCulture));
            var remoteReport = WanxiangRemotePath.Combine(remoteProject, "export-report.json");

            byte[] bytes;
            using (var data = new WanxiangDataClient(settings.WanxiangBaseUrl, settings.WanxiangApiKey))
                bytes = data.DownloadFileBytes(remoteReport);
            string sha256;
            using (var stream = new MemoryStream(bytes, false))
            {
                var report = JsonFile.Read<ExportReport>(stream);
                if (report == null || !string.Equals(report.AssemblyUuid, canonicalUuid, StringComparison.OrdinalIgnoreCase) ||
                    report.AssemblyVersion != assemblyVersion)
                    throw new ValidationException("NAS 导出报告中的装配包 UUID 或版本与请求不符。");
                stream.Position = 0;
                sha256 = FileHash.Sha256(stream);
            }
            using (var parser = new WanxiangAssemblyParserClient(settings.AssemblyParserBaseUrl, settings.AssemblyParserProviderToken))
            {
                var preflight = parser.Preflight(canonicalUuid, assemblyVersion, sha256, projectCode, idempotencyKey: idempotencyKey);
                return new
                {
                    assembly_uuid = canonicalUuid, assembly_version = assemblyVersion, project_code = projectCode,
                    remote_project_directory = remoteProject, export_report_sha256 = sha256, preflight = preflight
                };
            }
        }

        private static void Report(Action<string> progress, WanxiangUploadLog log, string message)
        {
            if (log != null) log.Write("PROGRESS " + message);
            if (progress == null) return;
            try { progress(message); }
            catch { }
        }
    }
}
