using McloudClient.Core;
using Xunit;

namespace Panel.Tests;

/// <summary>AppConfig 单测（v4 §0.6 / 门禁 4A-5 / 验收 V6）。</summary>
public class AppConfigTests
{
    [Fact]
    public void PipeName_MatchesInstaller()
    {
        // installer.nsi:72 / install-service.sh:26 / config.rs:77 一致
        Assert.Equal("mcloud-client", AppConfig.PipeName);
    }

    [Fact]
    public void ServiceName_IsNotPipeName()
    {
        Assert.Equal("McloudCore", AppConfig.ServiceName);
        Assert.NotEqual(AppConfig.PipeName, AppConfig.ServiceName);
    }

    [Fact]
    public void SiteBaseUrl_IsFixed()
    {
        Assert.Equal("https://origin.wxmuma.cn", AppConfig.SiteBaseUrl);
    }

    [Fact]
    public void ResolvePipeName_Default()
    {
        Assert.Equal("mcloud-client", AppConfig.ResolvePipeName([]));
    }

    [Fact]
    public void ResolvePipeName_FullPath()
    {
        Assert.Equal("custom-pipe", AppConfig.ResolvePipeName(["--pipe", @"\\.\pipe\custom-pipe"]));
    }

    [Fact]
    public void ResolvePipeName_BareName()
    {
        Assert.Equal("custom-pipe", AppConfig.ResolvePipeName(["--pipe", "custom-pipe"]));
    }

    [Fact]
    public void ResolvePipeName_OtherArgsIgnored()
    {
        Assert.Equal("my-pipe", AppConfig.ResolvePipeName(["--other", "x", "--pipe", "my-pipe"]));
    }

    [Fact]
    public void ResolvePipeName_TrailingPipeFlag_NoValue_UsesDefault()
    {
        Assert.Equal("mcloud-client", AppConfig.ResolvePipeName(["--pipe"]));
    }
}