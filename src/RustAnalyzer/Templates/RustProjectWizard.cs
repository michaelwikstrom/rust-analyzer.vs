using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using EnvDTE;
using Microsoft.VisualStudio.TemplateWizard;

namespace KS.RustAnalyzer.Templates;

public sealed class RustProjectWizard : IWizard
{
    public static string CargoName(string projectName)
    {
        var name = Regex.Replace(projectName, "([A-Z]+)([A-Z][a-z])", "$1_$2");
        name = Regex.Replace(name, "([a-z0-9])([A-Z])", "$1_$2");
        name = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        if (name.Length == 0)
        {
            return "rust_app";
        }

        if (char.IsDigit(name[0]) || Array.IndexOf(
            new[]
            {
                "std", "core", "alloc", "proc_macro", "test", "build", "self", "super", "crate",
                "as", "async", "await", "break", "const", "continue", "dyn", "else", "enum", "extern",
                "false", "fn", "for", "if", "impl", "in", "let", "loop", "match", "mod", "move", "mut",
                "pub", "ref", "return", "static", "struct", "trait", "true", "type", "unsafe", "use",
                "where", "while", "abstract", "become", "box", "do", "final", "gen", "macro", "override",
                "priv", "try", "typeof", "unsized", "virtual", "yield",
            },
            name) >= 0)
        {
            name = "rust_" + name;
        }

        return name;
    }

    public void RunStarted(object automationObject, Dictionary<string, string> replacementsDictionary, WizardRunKind runKind, object[] customParams)
    {
        replacementsDictionary["$cargoname$"] = CargoName(replacementsDictionary["$safeprojectname$"]);
    }

    public bool ShouldAddProjectItem(string filePath) => true;

    public void BeforeOpeningFile(ProjectItem projectItem)
    {
    }

    public void ProjectFinishedGenerating(Project project)
    {
    }

    public void ProjectItemFinishedGenerating(ProjectItem projectItem)
    {
    }

    public void RunFinished()
    {
    }
}
