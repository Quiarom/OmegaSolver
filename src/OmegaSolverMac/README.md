# OmegaSolver para macOS

Port beta v5.1.0 de OmegaSolver con Avalonia 11 y .NET 10. El proyecto es
independiente de la aplicación WPF y de la solución de Windows.

## Compilar

Con el SDK de .NET 10, desde la raíz del repositorio:

```sh
dotnet build src/OmegaSolverMac/OmegaSolverMac.csproj -c Release
```

Para publicar y empaquetar las versiones Apple Silicon e Intel, instala también
PowerShell 7 y ejecuta desde la raíz:

```sh
pwsh -File src/OmegaSolverMac/build_mac_beta.ps1
```

El script genera los paquetes sin firma en `artifacts/dist_mac/`, junto con
[las instrucciones para testers](LEEME_TESTERS_MAC.txt). No se necesita Xcode
para la compilación cruzada.

## Control de acceso opcional

La compilación pública abre directamente la ventana principal: no pide clave
ni caduca. Para una compilación privada, establece la variable de entorno
`OmegaSolverMacBetaHashesFile` con la ruta absoluta de un archivo de texto
fuera del repositorio, antes de ejecutar `dotnet build` o el script. El archivo
debe contener un verificador SHA-256 hexadecimal por línea, calculado sobre
la clave sin espacios iniciales/finales, convertida a mayúsculas invariantes y
codificada en UTF-8. Usa claves nuevas y aleatorias de alta entropía.

Los verificadores se incluyen únicamente en esa compilación privada. No
subas el archivo, las claves ni los paquetes privados al repositorio. El
control de acceso funciona sin red, caduca 30 días después de la fecha UTC
de compilación y está pensado para distribuir betas, no como barrera de seguridad.

Los reportes de la beta se guardan localmente y se pueden exportar desde la app.
