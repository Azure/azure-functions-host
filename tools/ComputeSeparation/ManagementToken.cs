// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Azure.Functions.ComputeSeparation;

/// <summary>
/// Creates short-lived HS256 platform tokens in the format the platform sends with its management requests.
/// </summary>
internal static class ManagementToken
{
    internal const string HeaderName = "x-ms-site-token";
    internal const string LegionIssuer = "https://legion.core.azurewebsites.net";
    internal const string AppServiceIssuer = "https://appservice.core.azurewebsites.net";

    internal static string Create(byte[] key, string issuer, string audience)
    {
        string header = Base64Url.EncodeToString("""{"alg":"HS256","typ":"JWT"}"""u8);
        string payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = issuer,
            aud = audience,
            nbf = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(),
            exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds(),
        }));
        string content = $"{header}.{payload}";

        return $"{content}.{Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(content)))}";
    }
}
