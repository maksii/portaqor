# The image of every role of the lab. The runner copies its own build output beside this file, so the containers run what was just built.
FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY app .
# The user "app" of the .NET images, as in the image of the product.
USER 1654
ENTRYPOINT ["dotnet", "/app/Portaqor.Performance.dll"]
