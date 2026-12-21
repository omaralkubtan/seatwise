FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Seatwise.Api/Seatwise.Api.csproj Seatwise.Api/
RUN dotnet restore Seatwise.Api
COPY Seatwise.Api/ Seatwise.Api/
RUN dotnet publish Seatwise.Api -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Seatwise.Api.dll"]
