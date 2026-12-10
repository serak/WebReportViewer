# The sample site with the native renderer, in a Linux container. It runs the same on Linux,
# Windows (Docker Desktop, Linux containers) and macOS (Intel or Apple silicon).
#
# Build from the repository root, which the build needs for the library project:
#   docker build -f samples/SampleSite/Dockerfile -t rpt-sample .
#   docker run --rm -p 8080:8080 -v "/path/to/reports:/reports:ro" rpt-sample
# or simply:  docker compose up --build   (see compose.yaml)

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Project files first, so the restore layer is cached until a project file changes.
COPY Directory.Build.props nuget.config ./
COPY src/WebReportViewer.AspNetCore/WebReportViewer.AspNetCore.csproj src/WebReportViewer.AspNetCore/
COPY src/WebReportViewer.RptFormat/WebReportViewer.RptFormat.csproj src/WebReportViewer.RptFormat/
COPY samples/SampleSite/SampleSite.csproj samples/SampleSite/
RUN dotnet restore samples/SampleSite/SampleSite.csproj
COPY src/ src/
COPY samples/SampleSite/ samples/SampleSite/
RUN dotnet publish samples/SampleSite/SampleSite.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .

# The native renderer needs no Crystal runtime and no fonts: a face that is not installed is
# drawn with the standard PDF font of its kind, laid out with Crystal's own metrics. To embed
# the real faces, mount a folder of .ttf files and list it in RPT_FONTS (see docs/user-guide/docker.md).
ENV Reports__Engine=native \
    Reports__Path=/reports \
    LANG=en_US.UTF-8 \
    RPT_FONTS=/fonts

EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "SampleSite.dll"]
