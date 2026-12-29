# WorkerProxy runtime image for the compute-separation worker pod.
# The build context is the standard linux-x64 Native AOT publish output under
# out/pub/Functions.WorkerProxy/release_linux-x64.

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
WORKDIR /app

# Native AOT currently produces one required runtime artifact. Revisit if the publish layout changes.
COPY Azure.Functions.WorkerProxy ./

# The platform supplies WEBSITE_POD_NAME and CONTAINER_ENCRYPTION_KEY; management requests must carry a site token
# signed with that key (see README.md). Startup fails without a valid key.
# HTTP-capable workers require assignment httpProxyEndpoint before linking.
# Supply the runtime-reachable, scheme-less authority mapped to WORKERPROXY__HTTPPORT.
ENV WORKERPROXY__MANAGEMENTPORT=80 \
    WORKERPROXY__HTTPPORT=28080 \
    WORKERPROXY__RUNTIMEGRPCPORT=50053 \
    WORKERPROXY__WORKERGRPCPORT=50054
EXPOSE 80 28080 50053 50054
ENTRYPOINT ["./Azure.Functions.WorkerProxy"]
