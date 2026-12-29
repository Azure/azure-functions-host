// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the MIT License. See License.txt in the project root for license information.

using System;

namespace Microsoft.Azure.WebJobs.Script.Workers.Http
{
    public sealed class HttpWorkerServerErrorException : Exception
    {
        public HttpWorkerServerErrorException(int statusCode)
            : base($"The custom handler returned HTTP status code {statusCode}.")
        {
            StatusCode = statusCode;
        }

        public int StatusCode { get; }
    }
}
