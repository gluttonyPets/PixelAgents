namespace Client.Models;

/// <summary>Textos con los que se presenta una variable del pipeline al pedir su valor.</summary>
public static class VariableLabels
{
    public static string Marker(string key) => "{{" + key + "}}";

    public static string Hint(ProjectVariableResponse variable)
    {
        if (ProjectVariableTypes.IsFolder(variable.Type))
            return "Carpeta de la biblioteca: elige cual se envia en esta ejecucion";

        return string.IsNullOrWhiteSpace(variable.Description)
            ? $"Se sustituye en los prompts de todos los modulos como {Marker(variable.Key)}"
            : variable.Description!;
    }

    public static string Placeholder(ProjectVariableResponse variable) =>
        string.IsNullOrWhiteSpace(variable.Description) ? "(sin valor)" : variable.Description!;
}
