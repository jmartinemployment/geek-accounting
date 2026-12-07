// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System.Text;
using Api.Service;
using Xunit;

namespace AccountGo.BackendTests.Workspace;

public sealed class WorkspaceWhitelabelTests
{
    [Fact]
    public void Recognize_PngMagicBytes()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
        Assert.True(WorkspaceWhitelabel.TryRecognize(png, "image/png", out var type, out var error));
        Assert.Equal("image/png", type);
        Assert.Equal("", error);
    }

    [Fact]
    public void Recognize_SvgWordmark()
    {
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><rect width=\"10\" height=\"10\"/></svg>");
        Assert.True(WorkspaceWhitelabel.TryRecognize(svg, "image/svg+xml", out var type, out var error));
        Assert.Equal("image/svg+xml", type);
        Assert.Equal("", error);
    }

    [Fact]
    public void Reject_SvgWithScript()
    {
        var svg = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>");
        Assert.False(WorkspaceWhitelabel.TryRecognize(svg, "image/svg+xml", out _, out var error));
        Assert.Contains("script", error, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reject_UnknownBytes()
    {
        Assert.False(WorkspaceWhitelabel.TryRecognize(new byte[] { 1, 2, 3, 4 }, "text/plain", out _, out var error));
        Assert.Contains("PNG", error);
    }

    [Fact]
    public void Normalize_AccentAndTheme()
    {
        Assert.Equal("geek", WorkspaceWhitelabel.NormalizeThemeId("Geek"));
        Assert.Equal("dark", WorkspaceWhitelabel.NormalizeSchemeId("DARK"));
        Assert.Equal("#C83803", WorkspaceWhitelabel.NormalizePrimaryColor("#C83803"));
        Assert.Null(WorkspaceWhitelabel.NormalizePrimaryColor("orange"));
        Assert.Null(WorkspaceWhitelabel.NormalizeThemeId("not-a-theme"));
    }
}
