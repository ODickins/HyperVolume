# syntax=docker/dockerfile:1
# test/topology only: the OCFS2 driver with a fake agent and fake o2cb/device layers
# (tests/HyperVolume.Csi.Ocfs2.TopologyHost). run-topology.sh publishes the host self-contained (linux-x64) into
# <context>/app first; the repo's
# .dockerignore keeps tests/ out of the root context, so the context is that publish folder.
FROM mcr.microsoft.com/dotnet/aspnet:11.0
RUN apt-get update -qq && apt-get install -y -qq --no-install-recommends util-linux mount >/dev/null && rm -rf /var/lib/apt/lists/*
COPY app /app
ENTRYPOINT ["/app/HyperVolume.Csi.Ocfs2.TopologyHost"]
