// Copyright (c) 2015-2026 Marvin Perez and AccountGo contributors.
// SPDX-License-Identifier: AGPL-3.0-only

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Api.Service;

public sealed class WorkspaceWhitelabelAppearance
{
    [JsonPropertyName("themeId")]
    public string? ThemeId { get; set; }

    [JsonPropertyName("schemeId")]
    public string? SchemeId { get; set; }

    [JsonPropertyName("brandName")]
    public string? BrandName { get; set; }

    [JsonPropertyName("primaryColor")]
    public string? PrimaryColor { get; set; }
}

public static class WorkspaceWhitelabel
{
    public const int MaxUploadBytes = 2 * 1024 * 1024;
    public const int MaxBrandNameLength = 80;

    public static readonly IReadOnlySet<string> ThemeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "geek", "accountgo", "tokyo-night", "sapphire", "amber", "phosphor"
    };

    public static readonly IReadOnlySet<string> SchemeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "dark", "light", "system"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly Regex HexColor = new("^#(?:[0-9A-Fa-f]{3}|[0-9A-Fa-f]{6})$", RegexOptions.Compiled);

    public static WorkspaceWhitelabelAppearance Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new WorkspaceWhitelabelAppearance();
        try
        {
            return JsonSerializer.Deserialize<WorkspaceWhitelabelAppearance>(json, JsonOptions)
                ?? new WorkspaceWhitelabelAppearance();
        }
        catch (JsonException)
        {
            return new WorkspaceWhitelabelAppearance();
        }
    }

    public static string Serialize(WorkspaceWhitelabelAppearance appearance) =>
        JsonSerializer.Serialize(appearance, JsonOptions);

    public static string? NormalizeThemeId(string? value) => CanonicalId(value, ThemeIds);

    public static string? NormalizeSchemeId(string? value) => CanonicalId(value, SchemeIds);

    private static string? CanonicalId(string? value, IReadOnlySet<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        foreach (var id in allowed)
        {
            if (string.Equals(id, trimmed, StringComparison.OrdinalIgnoreCase))
                return id;
        }
        return null;
    }

    public static string? NormalizeBrandName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    public static string? NormalizePrimaryColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return HexColor.IsMatch(trimmed) ? trimmed : null;
    }

    public static bool TryReadUpload(IFormFile file, out byte[] bytes, out string contentType, out string error)
    {
        bytes = Array.Empty<byte>();
        contentType = "";
        error = "";

        if (file.Length <= 0)
        {
            error = "Choose a logo file.";
            return false;
        }

        if (file.Length > MaxUploadBytes)
        {
            error = "The selected file exceeds the 2 MB limit.";
            return false;
        }

        using var stream = file.OpenReadStream();
        using var memory = new MemoryStream(checked((int)file.Length));
        stream.CopyTo(memory);
        bytes = memory.ToArray();

        if (!TryRecognize(bytes, file.ContentType, out contentType, out error))
        {
            bytes = Array.Empty<byte>();
            return false;
        }

        return true;
    }

    public static bool TryRecognize(byte[] bytes, string? declaredType, out string contentType, out string error)
    {
        contentType = "";
        error = "";
        if (bytes.Length == 0)
        {
            error = "Choose a logo file.";
            return false;
        }

        if (IsPng(bytes))
        {
            contentType = "image/png";
            return true;
        }

        if (IsJpeg(bytes))
        {
            contentType = "image/jpeg";
            return true;
        }

        if (IsSvg(bytes, out var svgError))
        {
            if (svgError != null)
            {
                error = svgError;
                return false;
            }

            contentType = "image/svg+xml";
            return true;
        }

        var declared = (declaredType ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();
        if (declared is "image/png" or "image/jpeg" or "image/jpg" or "image/svg+xml")
        {
            error = "The file did not match its declared image type.";
            return false;
        }

        error = "Use a PNG, JPEG, or SVG logo.";
        return false;
    }

    private static bool IsPng(byte[] bytes) =>
        bytes.Length >= 8
        && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
        && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

    private static bool IsJpeg(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private static bool IsSvg(byte[] bytes, out string? error)
    {
        error = null;
        var start = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            start = 3;
        if (bytes.Length - start < 4)
            return false;

        var head = Encoding.UTF8.GetString(bytes, start, Math.Min(bytes.Length - start, 256)).TrimStart();
        if (!(head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
              || (head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && head.Contains("<svg", StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        var text = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        if (ContainsUnsafeSvg(text))
        {
            error = "The SVG contains script or embedded content that is not allowed.";
            return true;
        }

        return true;
    }

    private static bool ContainsUnsafeSvg(string text)
    {
        var lower = text.ToLowerInvariant();
        return lower.Contains("<script")
            || lower.Contains("javascript:")
            || lower.Contains("<foreignobject")
            || Regex.IsMatch(lower, @"\son[a-z]+\s*=");
    }
}
