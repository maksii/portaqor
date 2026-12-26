# The image of every app of the lab on Azure: the build output of the lab and k6. The context holds app/, see build.sh.
FROM grafana/k6:latest AS k6
FROM mcr.microsoft.com/dotnet/aspnet:11.0
COPY --from=k6 /usr/bin/k6 /usr/bin/k6
COPY app /app
# Where the scripts of k6 read the contacts, and a folder that looks like the repository to the runner, which writes its results there.
RUN mkdir /load /work && touch /work/Portaqor.slnx && chown -R 1654 /load /work
WORKDIR /work
USER 1654
ENTRYPOINT ["dotnet", "/app/Portaqor.Performance.dll"]
