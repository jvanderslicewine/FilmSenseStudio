#nullable disable
using System.Collections.Generic;
using FilmSenseStudio.Data;

namespace FilmSenseStudio.Analysis;

/// <summary>
/// Serializable snapshot of the entire analysis workspace (data + models + last fit results),
/// saved as a Sense Studio project (.fsproj).
/// </summary>
public sealed class ProjectData
{
    /// <summary>"1.0", or "1.1" from projects whose model intensity-fit flag is the user's own (older ones predate it).</summary>
    public string Version { get; set; } = "1.0";
    public string LastFileName { get; set; } = string.Empty;
    public int ActiveSampleIndex { get; set; }
    public bool FitAngleEnabled { get; set; }
    public int OpticalPropertiesLayerIndex { get; set; } = -1;

    public List<ProjectSample> Samples { get; set; } = new();

    public double LastFitMse { get; set; } = double.NaN;
    public List<ProjectParam> LastFitParameters { get; set; } = new();

    /// <summary>A System Model analysis (instead of <see cref="Samples"/>), or null.</summary>
    public SystemModelProject SystemAnalysis { get; set; }

    /// <summary>Completed multi-sample analyses (the Analysis Report notes values that came from one); empty in older projects.</summary>
    public List<MsaRecord> MsaHistory { get; set; } = new();

    /// <summary>The Mueller matrix measurement shown with the data (Mueller file text), or null.</summary>
    public string MuellerText { get; set; }

    /// <summary>The model's backside reflection and transmission settings from before a straight-through Mueller matrix
    /// measurement turned them on: they come back with the next data that are not one. Null when none did.</summary>
    public bool? BacksideBeforeStraightThrough { get; set; }
    public bool? TransmissionBeforeStraightThrough { get; set; }
}

public sealed class ProjectSample
{
    public string Label { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public bool IsSelected { get; set; } = true;

    public SampleDataType DataType { get; set; } = SampleDataType.Ellipsometry;

    /// <summary>Ellipsometry data (when <see cref="DataType"/> is Ellipsometry).</summary>
    public EllipsometryData Data { get; set; }

    /// <summary>The Mueller matrix measurement <see cref="Data"/> were reduced from (its file text), when they are one's
    /// N, C, S in a multi-sample project; null otherwise.</summary>
    public string MuellerText { get; set; }

    /// <summary>Reflectance/transmittance data (when <see cref="DataType"/> is Reflection/Transmission).</summary>
    public IntensityData Intensity { get; set; }

    /// <summary>The sample's optical model serialized with polymorphic type handling.</summary>
    public string ModelJson { get; set; } = string.Empty;

    /// <summary>Included in the multi-sample fit, and its weight there (percent); older projects: included at 100 %.</summary>
    public bool IncludeInFit { get; set; } = true;
    public double FitWeightPercent { get; set; } = 100.0;
}

public sealed class ProjectParam
{
    public string Name { get; set; } = string.Empty;
    public double Value { get; set; }
}

/// <summary>A System Model analysis (Gen4 instrument matrices) in a project: the data and the setup as JSON (compact,
/// inside the indented project file), the selected record and chip, and the last Fit-all-records result.</summary>
public sealed class SystemModelProject
{
    public string DataJson { get; set; } = string.Empty;
    public int RecordIndex { get; set; }
    public int ActiveChip { get; set; } = -1;
    public string SetupJson { get; set; } = string.Empty;
    public string BatchJson { get; set; }
}

/// <summary>The System Model setup: system parameters (values, modes, fit flags, limits), the LEDs in the fit, and the
/// beam-splitter chips. Also the content of a System Model history entry.</summary>
public sealed class SystemSetup
{
    public string ParametersJson { get; set; } = string.Empty;
    public bool[] IncludedLeds { get; set; }
    public List<SystemChipSetup> Chips { get; set; } = new();
}

public sealed class SystemChipSetup
{
    public string Name { get; set; } = string.Empty;
    public FilmSenseStudio.SystemModel.BeamSplitterForm Form { get; set; }
    public bool AverageOverLed { get; set; }
    public string ModelJson { get; set; } = string.Empty;
}
