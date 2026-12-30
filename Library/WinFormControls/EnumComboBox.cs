using System;
using System.Globalization;
using System.Linq;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Windows.Forms;

namespace CsvTools;

public class EnumComboBox : ComboBox
{
  public sealed class EnumEntry
  {
    public EnumEntry(object value, string display)
    {
      Value = value;
      Display = display;
    }
    public object Value { get; }
    public string Display { get; }
  }

  private Type? _enumType;

  public EnumComboBox()
  {
    DropDownStyle = ComboBoxStyle.DropDownList;
    DisplayMember = nameof(EnumEntry.Display);
    ValueMember = nameof(EnumEntry.Value);
  }

  [Category("Data")]
  [Description("Enum type (or nullable enum type) used to populate the combo box.")]
  [DefaultValue(null)]
  [TypeConverter(typeof(EnumTypeConverter))]
  public Type? EnumType
  {
    get => _enumType;
    set
    {
      if (_enumType == value)
        return;

      _enumType = value;

      if (_enumType is null)
      {
        DataSource = null;
        return;
      }

      if (LicenseManager.UsageMode == LicenseUsageMode.Designtime)
        return;

      SetEnumDataSource();
    }
  }

  [Browsable(false)]
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  public IReadOnlyCollection<object>? HiddenValues { get; set; }

  public void Initialize(
      object? currentValue = null,
      IReadOnlyCollection<object>? hidden = null,
      object? dataSource = null,
      string? dataMember = null,
      DataSourceUpdateMode updateMode = DataSourceUpdateMode.OnPropertyChanged)
  {
    if (hidden is not null)
      HiddenValues = hidden;

    SetEnumDataSource(currentValue, HiddenValues);

    if (dataSource is not null && !string.IsNullOrWhiteSpace(dataMember))
      BindTo(dataSource, dataMember, updateMode);
  }

  public void BindTo(
      object dataSource,
      string dataMember,
      DataSourceUpdateMode updateMode = DataSourceUpdateMode.OnPropertyChanged)
  {
    var existing = DataBindings[nameof(SelectedValue)];
    if (existing is not null)
      DataBindings.Remove(existing);

    DataBindings.Add(
        nameof(SelectedValue),
        dataSource,
        dataMember,
        formattingEnabled: true,
        updateMode);
  }

  public void SetEnumDataSource(object? currentValue = null, IReadOnlyCollection<object>? hidden = null)
  {
    if (hidden is not null || currentValue is null)
      HiddenValues = hidden;

    var candidateType = _enumType;
    if (candidateType is null)
    {
      if (currentValue is null)
      {
        if (Site?.DesignMode == true || LicenseManager.UsageMode == LicenseUsageMode.Designtime)
          return;

        throw new ArgumentNullException(nameof(currentValue));
      }

      candidateType = currentValue.GetType();
    }

    var enumType = Nullable.GetUnderlyingType(candidateType) ?? candidateType;
    if (!enumType.IsEnum)
      throw new ArgumentException("Type must be an enum or nullable enum.", nameof(currentValue));

    _enumType = enumType;

    var items = new List<EnumEntry>();
    foreach (var rawItem in Enum.GetValues(enumType))
    {
      var value = Enum.ToObject(enumType, rawItem);

      if (HiddenValues != null && HiddenValues.Contains(value))
        continue;

      items.Add(new EnumEntry(value, ((Enum) value).Display()));
    }

    SuspendLayout();
    try
    {
      DisplayMember = nameof(EnumEntry.Display);
      ValueMember = nameof(EnumEntry.Value);
      DataSource = items;
    }
    finally
    {
      ResumeLayout();
    }

    if (currentValue is not null && items.Count > 0)
    {
      SelectedValue = currentValue.GetType() == enumType
          ? currentValue
          : Enum.ToObject(enumType, currentValue);
    }
  }
}
public sealed class EnumTypeConverter : TypeConverter
{
  public override bool GetStandardValuesSupported(ITypeDescriptorContext? context)
  {
    return true;
  }

  public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context)
  {
    return false;
  }

  public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
  {
    var enums = new List<Type>();
    var assemblies = AppDomain.CurrentDomain.GetAssemblies();

    for (int i = 0; i < assemblies.Length; i++)
    {
      var asm = assemblies[i];
      if (IsDynamicAssembly(asm))
        continue;

      Type?[]? types;
      try
      {
        types = asm.GetTypes();
      }
      catch (ReflectionTypeLoadException ex)
      {
        types = ex.Types;
      }
      catch
      {
        continue;
      }

      if (types == null)
        continue;

      for (int j = 0; j < types.Length; j++)
      {
        var t = types[j];
        if (t != null && t.IsEnum && (t.IsPublic || t.IsNestedPublic))
          enums.Add(t);
      }
    }

    enums.Sort(delegate (Type a, Type b)
    {
      return string.Compare(a.FullName, b.FullName, StringComparison.Ordinal);
    });

    return new StandardValuesCollection(enums.ToArray());
  }

  private static bool IsDynamicAssembly(Assembly? asm)
  {
    if (asm == null)
      return true;

    try
    {
      var prop = typeof(Assembly).GetProperty("IsDynamic");
      if (prop != null)
      {
        var val = prop.GetValue(asm, null);
        if (val is bool isDynamic && isDynamic)
          return true;
      }
    }
    catch
    {
      return true;
    }

    try
    {
      var loc = asm.Location;
      return string.IsNullOrEmpty(loc);
    }
    catch
    {
      return true;
    }
  }

  public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType)
  {
    return sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);
  }

  public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
  {
    var name = value as string;
    if (!string.IsNullOrWhiteSpace(name))
    {
      var found = Type.GetType(name, false);
      if (found != null)
        return found;

      var assemblies = AppDomain.CurrentDomain.GetAssemblies();
      for (int i = 0; i < assemblies.Length; i++)
      {
        var match = assemblies[i].GetType(name, false);
        if (match != null)
          return match;
      }
    }

    return base.ConvertFrom(context, culture, value) ?? value;
  }
}