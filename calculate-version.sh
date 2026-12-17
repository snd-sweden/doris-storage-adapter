#!/usr/bin/env bash

docker run -q --rm -v "$PWD":/src \
    mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa \
    bash -lc '
        git config --global --add safe.directory /src && 
        dotnet tool install -g minver-cli --version 8.0.0 > /dev/null && 
        /root/.dotnet/tools/minver -t v /src
    '
