// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System.Buffers.Text;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Functions.Mtls;

namespace Azure.Functions.ComputeSeparation;

/// <summary>
/// Creates the platform request that specializes the placeholder Host (<c>POST /admin/instance/assign</c>).
/// </summary>
internal static class HostAssignment
{
    public static HttpRequestMessage CreateRequest(
        string encryptionKey, string hostContainerName, int siteId, string siteName, MtlsCredentialData workerMtls)
    {
        byte[] key = Convert.FromHexString(encryptionKey);
        string context = JsonSerializer.Serialize(
            new { siteId, siteName, environment = new Dictionary<string, string>(), workerMtls }, JsonSerializerOptions.Web);
        HttpRequestMessage request = new(HttpMethod.Post, "/admin/instance/assign")
        {
            Content = JsonContent.Create(new { encryptedContext = Encrypt(key, context) }),
        };
        request.Headers.Authorization = new("Bearer", CreateAdminToken(key, hostContainerName));

        return request;
    }

    // Encrypts the assignment context in the format the Host decrypts: {iv}.{ciphertext}, both base64 (AES-CBC).
    private static string Encrypt(byte[] key, string value)
    {
        using Aes aes = Aes.Create();
        aes.Key = key;
        byte[] cipherText = aes.EncryptCbc(Encoding.UTF8.GetBytes(value), aes.IV);

        return $"{Convert.ToBase64String(aes.IV)}.{Convert.ToBase64String(cipherText)}";
    }

    // Creates a short-lived token the Host accepts for admin requests: a JWT signed (HS256) with the shared key.
    private static string CreateAdminToken(byte[] key, string hostContainerName)
    {
        string header = Base64Url.EncodeToString("""{"alg":"HS256","typ":"JWT"}"""u8);
        string payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = "https://appservice.core.azurewebsites.net",
            aud = hostContainerName,
            exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
        }));
        string signature = Base64Url.EncodeToString(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes($"{header}.{payload}")));

        return $"{header}.{payload}.{signature}";
    }
}
