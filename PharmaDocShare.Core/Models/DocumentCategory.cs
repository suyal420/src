namespace PharmaDocShare.Core.Models;

/// <summary>
/// Categories for classifying pharma documents.
/// </summary>
public enum DocumentCategory
{
    /// <summary>General uncategorized documents.</summary>
    General = 0,

    /// <summary>Standard Operating Procedure.</summary>
    SOP = 1,

    /// <summary>Batch manufacturing record.</summary>
    BatchRecord = 2,

    /// <summary>Certificate of Analysis.</summary>
    COA = 3,

    /// <summary>Material Safety Data Sheet.</summary>
    MSDS = 4,

    /// <summary>Validation documentation.</summary>
    ValidationDoc = 5,

    /// <summary>Regulatory submission or correspondence.</summary>
    Regulatory = 6,

    /// <summary>Document template.</summary>
    Template = 7
}
