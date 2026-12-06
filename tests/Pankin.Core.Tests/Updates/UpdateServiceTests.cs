using System.Net;
using System.Security.Cryptography;
using System.Text;
using Pankin.Core.Updates;
using Xunit;

namespace Pankin.Core.Tests.Updates;

public class UpdateServiceTests
{
    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        public int StatusCode { get; set; } = 200;
        public string? ResponseBody { get; set; }
        public int Requests { get; private set; }
        public string? LastUserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastUserAgent = request.Headers.UserAgent.ToString();

            var response = new HttpResponseMessage((HttpStatusCode)StatusCode);

            if (StatusCode is 403 or 429)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3600));
            }

            if (!string.IsNullOrEmpty(ResponseBody))
            {
                response.Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json");
            }

            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task CheckAsync_WhenNewerVersionAvailable_ShouldSetStateToAvailable()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 200,
            ResponseBody = """
                {
                  "tag_name": "v0.1.100",
                  "draft": false,
                  "prerelease": false,
                  "body": "## 新增\n- 划词超级面板\n\n欢迎体验新版本！",
                  "published_at": "2026-11-07T12:00:00Z",
                  "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.100",
                  "assets": []
                }
                """
        };

        string? openedUrl = null;
        using var service = new UpdateService(
            currentVersion: "0.1.99",
            openReleaseUrlOrInstall: url => openedUrl = url,
            handler: handler);

        Assert.Equal(UpdateState.Idle, service.State);

        int changes = 0;
        service.Changed += (_, _) => changes++;

        await service.CheckAsync();

        Assert.Equal(UpdateState.Available, service.State);
        Assert.NotNull(service.Latest);
        Assert.Equal("0.1.100", service.Latest.Version);
        Assert.Equal("https://github.com/demgkp1/Pankin/releases/tag/v0.1.100", service.Latest.PageUrl);
        Assert.Contains("划词超级面板", service.Latest.Notes);
        Assert.True(changes > 0);
        Assert.Contains("Pankin/0.1.99", handler.LastUserAgent);

        // 测试下载与就绪
        await service.DownloadAsync();
        Assert.Equal(UpdateState.Ready, service.State);
        Assert.Equal(1.0, service.DownloadProgress);

        // 测试在 Linux 下 InstallAndRestart 打开发布页面
        service.InstallAndRestart();
        Assert.Equal("https://github.com/demgkp1/Pankin/releases/tag/v0.1.100", openedUrl);
    }

    [Fact]
    public async Task CheckAsync_WhenVersionIsSameOrOlder_ShouldSetUpToDate()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 200,
            ResponseBody = """
                {
                  "tag_name": "v0.1.99",
                  "draft": false,
                  "prerelease": false,
                  "body": "当前稳定版",
                  "published_at": "2026-11-01T00:00:00Z",
                  "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.99"
                }
                """
        };

        using var service = new UpdateService(
            currentVersion: "0.1.99",
            handler: handler);

        await service.CheckAsync();

        Assert.Equal(UpdateState.UpToDate, service.State);
        Assert.Null(service.Latest);
    }

    [Fact]
    public async Task CheckAsync_WhenDraftOrPrerelease_ShouldIgnoreAndSetUpToDate()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 200,
            ResponseBody = """
                {
                  "tag_name": "v0.2.000",
                  "draft": true,
                  "prerelease": false,
                  "body": "内部测试草稿",
                  "published_at": "2026-11-07T00:00:00Z",
                  "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.2.000"
                }
                """
        };

        using var service = new UpdateService(
            currentVersion: "0.1.99",
            handler: handler);

        await service.CheckAsync();

        Assert.Equal(UpdateState.UpToDate, service.State);
    }

    [Fact]
    public async Task CheckAsync_WhenRateLimited_ShouldSetFailedAndNotRetryImmediately()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 429
        };

        using var service = new UpdateService(
            currentVersion: "0.1.99",
            handler: handler);

        await service.CheckAsync();
        Assert.Equal(UpdateState.Failed, service.State);
        Assert.Equal(UpdateStep.Check, service.FailedStep);
        Assert.Contains("限流", service.Error);

        int initialRequests = handler.Requests;
        await service.CheckAsync();
        Assert.Equal(initialRequests, handler.Requests); // 冷却期内不发送重复请求
    }

    [Fact]
    public void PlainNotes_ShouldStripMarkdownAndLimitLength()
    {
        string raw = "### 标题\n[链接描述](https://example.com)\n* **加粗内容**\n> 引用块";
        string plain = UpdateService.PlainNotes(raw);

        Assert.DoesNotContain("###", plain);
        Assert.DoesNotContain("https://example.com", plain);
        Assert.Contains("链接描述", plain);
        Assert.Contains("加粗内容", plain);

        string longText = new('a', 2500);
        string limited = UpdateService.PlainNotes(longText);
        Assert.Equal(2000, limited.Length);
    }

    private sealed class RoutingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task DownloadAsync_WhenAppImageAsset_ShouldSetExecutablePermissionsOnUnix()
    {
        byte[] payload = Encoding.UTF8.GetBytes("#!/bin/sh\necho pankin-appimage\n");
        string sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        const string assetName = "Pankin-0.1.100-x86_64.AppImage";

        var releaseJson = $$"""
            {
              "tag_name": "v0.1.100",
              "draft": false,
              "prerelease": false,
              "body": "AppImage release",
              "published_at": "2026-11-07T12:00:00Z",
              "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.100",
              "assets": [
                {
                  "name": "{{assetName}}",
                  "size": {{payload.Length}},
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.1.100/{{assetName}}"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 128,
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.1.100/SHA256SUMS.txt"
                }
              ]
            }
            """;

        using var handler = new RoutingHttpMessageHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                };
            }

            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{sha256}  {assetName}\n", Encoding.UTF8, "text/plain")
                };
            }

            if (url.EndsWith($"/{assetName}", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-update-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler);

            await service.CheckAsync();
            Assert.Equal(UpdateState.Available, service.State);

            await service.DownloadAsync();
            Assert.Equal(UpdateState.Ready, service.State);

            string downloadedPath = Path.Combine(tempDir, "updates", assetName);
            Assert.True(File.Exists(downloadedPath));

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(downloadedPath);
                Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task SelectsAppImageForAppImageRuntimeAndDebForDebianRuntime()
    {
        byte[] appImagePayload = Encoding.UTF8.GetBytes("appimage-binary-content");
        byte[] debPayload = Encoding.UTF8.GetBytes("deb-package-binary-content");
        string appImageSha = Convert.ToHexString(SHA256.HashData(appImagePayload)).ToLowerInvariant();
        string debSha = Convert.ToHexString(SHA256.HashData(debPayload)).ToLowerInvariant();

        const string appImageName = "Pankin-0.2.0-x86_64.AppImage";
        const string debName = "Pankin-0.2.0-amd64.deb";

        var releaseJson = $$"""
            {
              "tag_name": "v0.2.0",
              "draft": false,
              "prerelease": false,
              "body": "Multi-asset release",
              "published_at": "2026-11-10T12:00:00Z",
              "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.2.0",
              "assets": [
                {
                  "name": "{{appImageName}}",
                  "size": {{appImagePayload.Length}},
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.2.0/{{appImageName}}"
                },
                {
                  "name": "{{debName}}",
                  "size": {{debPayload.Length}},
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.2.0/{{debName}}"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 256,
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.2.0/SHA256SUMS.txt"
                }
              ]
            }
            """;

        using var handler = new RoutingHttpMessageHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{appImageSha}  {appImageName}\n{debSha}  {debName}\n", Encoding.UTF8, "text/plain") };
            if (url.EndsWith($"/{appImageName}", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(appImagePayload) };
            if (url.EndsWith($"/{debName}", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(debPayload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-runtime-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var appImageService = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: Path.Combine(tempDir, "appimage"),
                handler: handler,
                runtimeKind: UpdateRuntimeKind.AppImage);

            await appImageService.CheckAsync();
            Assert.True(appImageService.HasDownloadablePackage);
            await appImageService.DownloadAsync();
            Assert.Equal(UpdateState.Ready, appImageService.State);
            Assert.EndsWith(appImageName, appImageService.ReadyPackagePath);

            using var debService = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: Path.Combine(tempDir, "deb"),
                handler: handler,
                runtimeKind: UpdateRuntimeKind.DebianPackage);

            await debService.CheckAsync();
            Assert.True(debService.HasDownloadablePackage);
            await debService.DownloadAsync();
            Assert.Equal(UpdateState.Ready, debService.State);
            Assert.EndsWith(debName, debService.ReadyPackagePath);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task BackgroundCheckSkipsIgnoredVersionWhileManualCheckShowsIt()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 200,
            ResponseBody = """
                {
                  "tag_name": "v0.1.100",
                  "draft": false,
                  "prerelease": false,
                  "body": "New feature release",
                  "published_at": "2026-11-07T12:00:00Z",
                  "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.100",
                  "assets": []
                }
                """
        };

        string? persistedIgnored = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-ignore-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler,
                getIgnoredVersion: () => persistedIgnored,
                setIgnoredVersion: v => persistedIgnored = v);

            await service.CheckAsync(userInitiated: false);
            Assert.Equal(UpdateState.Available, service.State);
            Assert.Equal("0.1.100", service.Latest?.Version);

            service.IgnoreCurrentRelease();
            Assert.Equal("0.1.100", persistedIgnored);
            Assert.Equal("0.1.100", service.IgnoredVersion);
            Assert.Equal(UpdateState.UpToDate, service.State);
            Assert.Null(service.Latest);

            // 后台静默检查跳过已忽略版本
            await service.CheckAsync(userInitiated: false);
            Assert.Equal(UpdateState.UpToDate, service.State);
            Assert.Null(service.Latest);

            // 用户主动检查绕过忽略版本正常提示更新
            await service.CheckAsync(userInitiated: true);
            Assert.Equal(UpdateState.Available, service.State);
            Assert.Equal("0.1.100", service.Latest?.Version);

            service.ClearIgnoredVersion();
            Assert.Null(persistedIgnored);
            Assert.Null(service.IgnoredVersion);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task CheckPersistsLastCheckedTimestamp()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 200,
            ResponseBody = """
                {
                  "tag_name": "v0.1.99",
                  "draft": false,
                  "prerelease": false,
                  "body": "Up to date",
                  "published_at": "2026-11-01T00:00:00Z",
                  "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.99"
                }
                """
        };

        DateTimeOffset initial = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        DateTimeOffset? persisted = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-lastchecked-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler,
                initialLastChecked: initial,
                onLastCheckedChanged: ts => persisted = ts);

            Assert.Equal(initial, service.LastChecked);

            await service.CheckAsync();

            Assert.NotNull(persisted);
            Assert.True(persisted > initial);
            Assert.Equal(persisted, service.LastChecked);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task RestoreReadyVerifiesSidecarMetadataAndSha256()
    {
        byte[] payload = Encoding.UTF8.GetBytes("#!/bin/sh\necho verified-appimage\n");
        string sha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        const string assetName = "Pankin-0.1.100-x86_64.AppImage";

        var releaseJson = $$"""
            {
              "tag_name": "v0.1.100",
              "draft": false,
              "prerelease": false,
              "body": "Sidecar verification test",
              "published_at": "2026-11-07T12:00:00Z",
              "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.100",
              "assets": [
                {
                  "name": "{{assetName}}",
                  "size": {{payload.Length}},
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.1.100/{{assetName}}"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 128,
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.1.100/SHA256SUMS.txt"
                }
              ]
            }
            """;

        int assetRequests = 0;
        using var handler = new RoutingHttpMessageHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{sha256}  {assetName}\n", Encoding.UTF8, "text/plain") };
            if (url.EndsWith($"/{assetName}", StringComparison.Ordinal))
            {
                assetRequests++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-sidecar-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var initial = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler))
            {
                await initial.CheckAsync();
                await initial.DownloadAsync();
                Assert.Equal(UpdateState.Ready, initial.State);
                Assert.Equal(1, assetRequests);
            }

            string metaPath = Path.Combine(tempDir, "updates", "ready.meta.json");
            string packagePath = Path.Combine(tempDir, "updates", assetName);
            Assert.True(File.Exists(metaPath));

            // 哈希一致时重启实例应自动恢复 Ready，且 CheckAsync 复用避免重复下载
            using (var restored = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler))
            {
                Assert.Equal(UpdateState.Ready, restored.State);
                Assert.Equal(packagePath, restored.ReadyPackagePath);
                Assert.Equal("0.1.100", restored.Latest?.Version);

                await restored.CheckAsync();
                Assert.Equal(UpdateState.Ready, restored.State);
                Assert.Equal(1, assetRequests);
            }

            // 篡改安装包字节后，新实例应拒绝恢复 Ready
            await File.WriteAllBytesAsync(packagePath, Encoding.UTF8.GetBytes("tampered-bytes-not-matching-sha256!"));
            using (var tampered = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler))
            {
                Assert.Equal(UpdateState.Idle, tampered.State);
                Assert.Null(tampered.ReadyPackagePath);
                Assert.Null(tampered.Latest);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    private sealed class BlockingDownloadStream(TaskCompletionSource firstChunkSent) : Stream
    {
        private bool _sentFirstChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirstChunk)
            {
                _sentFirstChunk = true;
                byte[] chunk = Encoding.UTF8.GetBytes("partial-data");
                chunk.CopyTo(buffer);
                firstChunkSent.TrySetResult();
                return chunk.Length;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class StreamingHttpContent(Stream stream) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            stream.CopyToAsync(target);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult(stream);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task CancelDownload_RevertsToAvailableAndDeletesPartial()
    {
        const string assetName = "Pankin-0.1.100-x86_64.AppImage";
        string fakeSha = new('a', 64);
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var releaseJson = $$"""
            {
              "tag_name": "v0.1.100",
              "draft": false,
              "prerelease": false,
              "body": "Cancel test",
              "published_at": "2026-11-07T12:00:00Z",
              "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.100",
              "assets": [
                {
                  "name": "{{assetName}}",
                  "size": 10240,
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.1.100/{{assetName}}"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 128,
                  "browser_download_url": "https://github.com/demgkp1/Pankin/releases/download/v0.1.100/SHA256SUMS.txt"
                }
              ]
            }
            """;

        using var handler = new RoutingHttpMessageHandler(request =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") };
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{fakeSha}  {assetName}\n", Encoding.UTF8, "text/plain") };
            if (url.EndsWith($"/{assetName}", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamingHttpContent(new BlockingDownloadStream(firstChunkSent)) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-cancel-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler);

            await service.CheckAsync();
            Assert.Equal(UpdateState.Available, service.State);

            var downloadTask = service.DownloadAsync();
            await firstChunkSent.Task;
            service.CancelDownload();
            await downloadTask;

            Assert.Equal(UpdateState.Available, service.State);
            Assert.Equal(0, service.DownloadProgress);
            Assert.Null(service.Error);
            Assert.False(File.Exists(Path.Combine(tempDir, "updates", assetName + ".partial")));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }

    [Fact]
    public async Task InstallAndRestart_UsesInstallHandlerAndHandlesFailure()
    {
        var handler = new MockHttpMessageHandler
        {
            StatusCode = 200,
            ResponseBody = """
                {
                  "tag_name": "v0.1.100",
                  "draft": false,
                  "prerelease": false,
                  "body": "Install handler test",
                  "published_at": "2026-11-07T12:00:00Z",
                  "html_url": "https://github.com/demgkp1/Pankin/releases/tag/v0.1.100",
                  "assets": []
                }
                """
        };

        UpdateInstallRequest? captured = null;
        string tempDir = Path.Combine(Path.GetTempPath(), "pankin-install-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var service = new UpdateService(
                currentVersion: "0.1.99",
                dataDirectory: tempDir,
                handler: handler,
                runtimeKind: UpdateRuntimeKind.DebianPackage,
                installHandler: req =>
                {
                    captured = req;
                    return false;
                });

            await service.CheckAsync();
            await service.DownloadAsync();
            Assert.Equal(UpdateState.Ready, service.State);

            service.InstallAndRestart();

            Assert.NotNull(captured);
            Assert.Equal(UpdateRuntimeKind.DebianPackage, captured!.RuntimeKind);
            Assert.Equal("0.1.100", captured.TargetVersion);
            Assert.Null(captured.PackagePath);
            Assert.Equal("https://github.com/demgkp1/Pankin/releases/tag/v0.1.100", captured.ReleasePageUrl);
            Assert.Equal(UpdateState.Failed, service.State);
            Assert.Equal(UpdateStep.Install, service.FailedStep);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { }
        }
    }
}
