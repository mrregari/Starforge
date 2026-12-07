#!/bin/sh
exec env -u WAYLAND_DISPLAY dotnet run --project src/Client
