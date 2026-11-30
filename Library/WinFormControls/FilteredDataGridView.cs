/*
 * CSVQuickViewer - A CSV viewing utility - Copyright (C) 2014 Raphael Nöldner
 *
 * This program is free software: you can redistribute it and/or modify it under the terms of the GNU Lesser Public
 * License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty
 * of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU Lesser Public License for more details.
 *
 * You should have received a copy of the GNU Lesser Public License along with this program.
 * If not, see http://www.gnu.org/licenses/ .
 *
 */
#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace CsvTools;

/// <summary>
/// An enhanced <see cref="DataGridView"/> providing:
/// <list type="bullet">
///   <item>Interactive column filtering</item>
///   <item>Automatic column sizing based on content</item>
///   <item>Highlighting and multi-line text support</item>
///   <item>Large-text expansion via button cells</item>
///   <item>Improved copy/paste behavior</item>
/// </list>
/// This control is intended for viewing CSV or structured tabular data
/// with high usability and custom formatting options.
/// </summary>
public partial class FilteredDataGridView : DataGridView
{

  // Keep track of the Filters per column (index)
  private readonly Dictionary<int, ColumnFilterLogic> m_FilterLogic = new Dictionary<int, ColumnFilterLogic>();
  private readonly Image m_ImgFilterIndicator;
  private DataTable m_DataTable = new DataTable();
  private bool m_Disposed;
  private IFileSetting? m_FileSetting;
  private int m_MenuItemColumnIndex;
  private int m_ShowButtonAtLength = 1000;
  /// <summary>
  /// Occurs when the number of visible rows in the grid changes.
  /// This typically happens after filtering, sorting, or when the underlying
  /// <see cref="DataTable"/> data changes.
  /// </summary>
  public event EventHandler? RowCountChanged;

  /// <summary>
  /// Raises the <see cref="RowCountChanged"/> event.
  /// </summary>
  /// <param name="newCount">The current number of visible rows.</param>
  private void SetRowCount(int newCount)
  {
    if (RowCount== newCount)
      return;
    RowCount= newCount; // Ensure the DataGridView's RowCount is in sync with the actual data
    RowCountChanged?.Invoke(this, EventArgs.Empty);
  }

  /// <summary>
  /// Initializes a new instance of the <see cref="FilteredDataGridView"/> class.
  /// Sets up default behaviors for Virtual Mode and custom cell painting.
  /// </summary>
  public FilteredDataGridView()
  {
    InitializeComponent();
    FontChanged += PassOnFontChanges;

    var resources = new ComponentResourceManager(typeof(FilteredDataGridView));
    m_ImgFilterIndicator = (resources.GetObject("filter_small") as Image) ??
                           throw new InvalidOperationException("Resource not found");

    VirtualMode = true;
    AutoGenerateColumns = false;
    AllowUserToAddRows = false;

    if (contextMenuStripHeader.LayoutSettings is TableLayoutSettings tableLayoutSettings)
      tableLayoutSettings.ColumnCount = 3;

    ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
    ColumnHeaderMouseClick += FilteredDataGridView_ColumnHeaderMouseClick;


    CellMouseClick += FilteredDataGridView_CellMouseClick;
    CellPainting += HighlightCellPainting;
    ColumnWidthChanged += FilteredDataGridView_ColumnWidthChanged;
    CellValueNeeded += FilteredDataGridView_CellValueNeeded;
    KeyDown += FilteredDataGridView_KeyDown;
    DataError += (_, e) =>
    {
      if (e.Exception== null)
        return;
      Logger.Warning(e.Exception, "DataGridView data error");
      e.ThrowException = false;
    };
    // Inside FilteredDataGridView.cs constructor or initialization logic
    DefaultCellStyle.ForeColor = Color.Black;
    DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

    Microsoft.Win32.SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;

    FontChanged += (_, _) =>
    {
      AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCells);
      SetRowHeight();
    };
  }

  private void FilteredDataGridView_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
  {
    if (e.Button != MouseButtons.Left || e.ColumnIndex < 0) return;

    var columnName = Columns[e.ColumnIndex].DataPropertyName;
    // 1. Determine direction: Toggle if already sorting this column
    var direction = (DataTable.DefaultView.Sort.StartsWith("[" + columnName + "] ASC", StringComparison.Ordinal))
        ? ListSortDirection.Descending : ListSortDirection.Ascending;

    Sort(Columns[e.ColumnIndex], direction);
  }

  public override void Sort(DataGridViewColumn dataGridViewColumn, ListSortDirection direction)
  {
    // 1. Apply directly to the DataView to avoid InvalidOperationException
    DataTable.DefaultView.Sort = $"[{dataGridViewColumn.DataPropertyName}] {(direction == ListSortDirection.Ascending ? "ASC" : "DESC")}";

    // 2. Clear glyphs from ALL columns first
    foreach (DataGridViewColumn col in Columns)
      col.HeaderCell.SortGlyphDirection = SortOrder.None;

    // 3. Set the Glyph for the active column only
    dataGridViewColumn.HeaderCell.SortGlyphDirection = direction == ListSortDirection.Ascending ? SortOrder.Ascending : SortOrder.Descending;

    // 4. Refresh the grid
    Invalidate();
  }


  /// <summary>
  /// Gets or sets the <see cref="CancellationToken"/> used to interrupt long-running operations like column width measurement.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public CancellationToken CancellationToken
  {
    get;
    set;
  } = CancellationToken.None;

  /// <summary>
  /// Gets the current RowFilter string applied to the <see cref="DataTable.DefaultView"/>.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public string CurrentFilter => DataTable.DefaultView.RowFilter ?? string.Empty;

  /// <summary>
  /// Gets or sets a value indicating whether data loading is complete.
  /// Suppresses expensive UI updates when <c>false</c>.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public bool DataLoaded { get; set; } = true;

  /// <summary>
  /// Gets or sets the <see cref="DataTable"/> that provides data for this control.
  /// Updating this property triggers column generation and row count synchronization.
  /// </summary>
  [RefreshProperties(RefreshProperties.Repaint)]
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  public DataTable DataTable
  {
    get => m_DataTable;
    set
    {
      m_DataTable = value ?? new DataTable();
      try
      {
        GenerateDataGridViewColumn();
        SetRowCount(m_DataTable.Rows.Count);
      }
      catch (OperationCanceledException)
      {
        // Ignore
      }
      catch
      {
        throw;
      }
    }
  }

  /// <summary>
  /// Gets or sets the file settings containing column metadata and formatting rules.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public IFileSetting? FileSetting
  {
    get => m_FileSetting;
    set
    {
      m_FileSetting = value;
      toolStripMenuItemCF.Enabled = m_FileSetting != null;
    }
  }

  /// <summary>
  /// Sets the settings for guessing data types during filling.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public FillGuessSettings? FillGuessSettings
  {
    internal get;
    set;
  }

  /// <summary>
  /// Sets the number of columns to freeze at the left of the grid based on display order.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public int FrozenColumns
  {
    get => Columns.Cast<DataGridViewColumn>().Count(col => col.Frozen);
    set
    {
      foreach (DataGridViewColumn col in Columns)
        col.Frozen = col.DisplayIndex < value;
    }
  }

  /// <summary>
  /// Gets a JSON-serialized representation of the current view settings (columns, filters, sort).
  /// </summary>
  public string GetViewStatus => ViewSetting.StoreViewSetting(Columns, m_FilterLogic.Values, SortedColumn, SortOrder);

  /// <summary>
  /// Gets or sets the text string to be visually highlighted within cells.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public string   HighlightText { get; set; } = string.Empty;

  /// <summary>
  /// Gets or sets the HTML style applied during copy/paste operations.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public HtmlStyle HtmlStyle { get; set; } = HtmlStyle.Default;

  /// <summary>
  /// Gets or sets the character threshold for string cells.
  /// Cells exceeding this length are converted to <see cref="DataGridViewButtonColumn"/> to prevent UI lag.
  /// </summary>
  [Bindable(true)]
  [Browsable(true)]
  [DefaultValue(500)]
  public int ShowButtonAtLength
  {
    get => m_ShowButtonAtLength;
    set
    {
      var newVal = value < 10 ? 10 : value;
      if (m_ShowButtonAtLength == newVal)
        return;
      m_ShowButtonAtLength = newVal;
      try
      {
        GenerateDataGridViewColumn();
      }
      catch (OperationCanceledException)
      {
        // Ignore
      }
    }
  }

  public void ApplyFilters() =>
   this.RunWithHourglass(() =>
   {
     CancellationToken.ThrowIfCancellationRequested();
     SetRowFilter(GetFilterExpression(-1));
   });

  /// <summary>
  /// Aggregates all active column filters and applies them to the <see cref="DataTable.DefaultView"/>.
  /// Synchronizes the <see cref="DataGridView.RowCount"/>.
  /// </summary>
  private void SetRowFilter(string filterExpression)
  {
    toolStripMenuItemFilterRemoveAllFilter.Enabled = filterExpression.Length > 0;
    // No change → nothing to do
    if (string.Equals(filterExpression, DataTable.DefaultView.RowFilter, StringComparison.Ordinal))
      return;

    // Capture current scroll position and selection before unbinding
    int firstDisplayedRowIndex = FirstDisplayedScrollingRowIndex;
    int selectedRowIndex = CurrentCell?.RowIndex ?? -1;
    SuspendLayout();
    try
    {
      CancellationToken.ThrowIfCancellationRequested();
      CancellationToken.ThrowIfCancellationRequested();
      // Temporarily unbind the data source to stop the grid from 
      // processing row additions/removals one by one during filtering
      var dataSource = DataSource;
      DataSource = null;
      try
      {
        // 2. Apply your complex filter expression safely off-grid
        DataTable.DefaultView.RowFilter = filterExpression;

        // 3. Sync row count while detached
        SetRowCount(DataTable.DefaultView.Count);
      }
      finally
      {
        // 4. Re-attach the data source in one single bulk operation
        DataSource = dataSource;
        // Restore scroll position and focus if they are still within valid bounds
        if (firstDisplayedRowIndex >= 0 && firstDisplayedRowIndex < DataTable.DefaultView.Count)
        {
          FirstDisplayedScrollingRowIndex = firstDisplayedRowIndex;
        }
        if (selectedRowIndex >= 0 && selectedRowIndex < DataTable.DefaultView.Count)
        {
          CurrentCell = Rows[selectedRowIndex].Cells[0];
        }
      }
    }
    finally
    {
      // Ensure UI layout and painting resume even if something throws
      ResumeLayout();
    }
  }

  /// <summary>
  /// Resizes column widths based on the actual content of the <see cref="DataTable"/> rather than just visible cells.
  /// </summary>
  private new void AutoResizeColumns()
  {
    using var graphics = CreateGraphics();
    int minWith = TextRenderer.MeasureText(graphics, "12345678", Font).Width;
    int maxGuidWith = TextRenderer.MeasureText(graphics, "4B3D8135-5EA3-4AFC-A912-A768BDB4795E", Font).Width;
    int maxDecimalWith = TextRenderer.MeasureText(graphics, "123456789.11", Font).Width;
    int counter = 0;
    foreach (DataColumn dataColumn in DataTable.Columns)
    {
      foreach (DataGridViewColumn gridColumn in Columns)
      {
        if (counter++ % 50 == 0)
          CancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(gridColumn.DataPropertyName, dataColumn.ColumnName,
              StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        gridColumn.Width = GetColumnWith(graphics, dataColumn, DataTable.Rows, minWith, maxGuidWith, maxDecimalWith) + 5;
        break;
      }
    }
  }

  /// <summary>
  /// Sets a filter based on the value of the currently selected cell.
  /// </summary>
  public void FilterCurrentCell()
  {
    try
    {
      if (CurrentCell is null)
        return;
      var filter = m_FilterLogic[m_MenuItemColumnIndex];
      filter.SetFilter(CurrentCell.Value ?? string.Empty);
      ApplyFilters();
    }
    catch (Exception ex)
    {
      Logger.Warning("Error in FilterCurrentCell", ex);
    }
  }

  /// <summary>
  /// Retrieves the filter logic instance for a specific column.
  /// </summary>
  /// <param name="columnIndex">The zero-based index of the column.</param>
  /// <returns>The <see cref="ColumnFilterLogic"/> for the specified column.</returns>
  public ColumnFilterLogic GetColumnFilter(int columnIndex) => m_FilterLogic[columnIndex];

  /// <summary>
  /// Combines the filter expressions from all columns into a single string, optionally excluding one column.
  /// </summary>
  /// <param name="exclude">The index of the column to exclude from the expression, or -1 to include all.</param>
  /// <returns>A combined SQL-like filter statement.</returns>
  private string GetFilterExpression(int exclude) =>
    m_FilterLogic.Where(x => x.Key != exclude && x.Value.Active && !string.IsNullOrEmpty(x.Value.FilterExpression)).Select(x => x.Value.FilterExpression).Join("\nAND\n");

  /// <summary>
  /// Iterates through visible columns and hides those that contain only <see cref="DBNull"/> values across the entire dataset.
  /// </summary>
  /// <returns><c>true</c> if any columns were hidden; otherwise, <c>false</c>.</returns>
  public bool HideEmptyColumns()
  {
    if (Columns.Count == 0)
      return false;

    var hasChanges = false;
    foreach (DataGridViewColumn col in Columns)
    {
      if (CancellationToken.IsCancellationRequested)
        break;
      if (col.Visible)
      {
        bool hasData = false;
        var localView = DataTable.DefaultView;
        for (int i = 0; i < localView.Count; i++)
        {
          if (localView[i][col.DataPropertyName] != DBNull.Value)
          {
            hasData = true;
            break;
          }
        }
        if (!hasData && col.Visible)
          col.Visible = false;
        hasChanges = true;
      }
    }

    return hasChanges;
  }

  /// <summary>
  /// Refreshes the UI by hiding empty columns and recalculating row heights.
  /// </summary>
  public void RefreshUi()
  {
    try
    {
      if (!HideEmptyColumns())
        return;
      SetRowHeight();
    }
    catch
    {
      // ignored
    }
  }

  /// <summary>
  /// Deactivates filters on all columns and refreshes the data view.
  /// </summary>
  public void RemoveAllFilter()
  {
    try
    {
      foreach (var toolStripFilter in m_FilterLogic.Values)
        toolStripFilter.Active = false;

      SetRowFilter(string.Empty);
    }
    catch
    {
      // ignored
    }
  }

  /// <summary>
  /// Restores view settings from a specified file.
  /// </summary>
  /// <param name="fileName">Path to the settings file.</param>
  public void ReStoreViewSetting(string fileName)
  {
    if (string.IsNullOrEmpty(fileName) || !FileSystemUtils.FileExists(fileName) || Columns.Count == 0)
      return;
    if (m_FileSetting is IFileSettingPhysicalFile basePhysical)
      basePhysical.ColumnFile = fileName;

    SetViewStatus(FileSystemUtils.ReadAllText(fileName));
  }

  /// <summary>
  /// Freezes or unfreezes a specific column. If freezing, the column is moved to the first available non-frozen position.
  /// </summary>
  /// <param name="colNum">The column index.</param>
  /// <param name="newStatus"><c>true</c> to freeze; <c>false</c> to unfreeze.</param>
  public void SetColumnFrozen(int colNum, bool newStatus)
  {
    if (newStatus)
    {
      var colFirstNoFrozen =
        (from col in Columns.OfType<DataGridViewColumn>().OrderBy(x => x.DisplayIndex)
         where !col.Frozen
         select col.DisplayIndex).FirstOrDefault();
      Columns[m_MenuItemColumnIndex].DisplayIndex = colFirstNoFrozen;
    }

    Columns[colNum].Frozen = newStatus;
  }

  /// <summary>
  /// Updates the visibility of multiple columns based on a dictionary of column names and boolean flags.
  /// </summary>
  /// <param name="items">Dictionary mapping column names to visibility status.</param>
  public void SetColumnVisibility(IDictionary<string, bool> items)
  {
    bool changes = false;
    foreach (KeyValuePair<string, bool> keyValuePair in items)
    {
      var dataGridViewColumn = Columns[keyValuePair.Key];
      if (dataGridViewColumn is null || dataGridViewColumn.Visible == keyValuePair.Value)
        continue;
      dataGridViewColumn.Visible = keyValuePair.Value;
      changes = true;
    }

    if (!changes)
      return;

    SetRowHeight();
  }

  public void SetToolStripMenu(int columnIndex, int rowIndex, MouseButtons mouseButtons)
  {
    try
    {
      m_MenuItemColumnIndex = columnIndex;
      if (mouseButtons == MouseButtons.Right && columnIndex > -1)
        toolStripMenuItemRemoveOne.Enabled =  m_FilterLogic[columnIndex].Active;

      if (mouseButtons == MouseButtons.Right && rowIndex == -1)
      {
        toolStripMenuItemFreeze.Text = Columns[columnIndex].Frozen ? "Unfreeze" : "Freeze";

        toolStripMenuItemSortAscending.Enabled = columnIndex > -1;
        toolStripMenuItemSortDescending.Enabled = columnIndex > -1;

        toolStripMenuItemSortAscending.Text = columnIndex > -1
          ? string.Format(
            CultureInfo.CurrentCulture,
            Convert.ToString(toolStripMenuItemSortAscending.Tag) ?? string.Empty,
            Columns[columnIndex].DataPropertyName)
          : "Sort ascending";

        toolStripMenuItemSortDescending.Text = columnIndex > -1
          ? string.Format(
            CultureInfo.CurrentCulture,
            Convert.ToString(toolStripMenuItemSortDescending.Tag) ?? string.Empty,
            Columns[columnIndex].DataPropertyName)
          : "Sort descending";
        var columnFormat = GetColumnFormat(columnIndex);
        toolStripMenuItemCF.Visible = columnFormat != null;
        toolStripSeparatorCF.Visible = columnFormat != null;
        if (columnFormat != null)
          toolStripMenuItemCF.Text = $"Change column format: {columnFormat.ValueFormat.DataType.Description()}";

        toolStripMenuItemRemoveOne.Enabled &= columnIndex != -1;
        contextMenuStripHeader.Show(Cursor.Position);
      }

      if (mouseButtons != MouseButtons.Right || rowIndex <= -1 || columnIndex <= -1)
        return;
      CurrentCell = Rows[rowIndex].Cells[columnIndex];
      contextMenuStripCell.Show(Cursor.Position);
    }
    catch (Exception ex)
    {
      Logger.Warning("Error in SetToolStripMenu ", ex);
    }
  }

  public void SetViewStatus(string newSetting)
  {
    ViewSetting.ReStoreViewSetting(newSetting, Columns, m_FilterLogic, Sort);
    ApplyFilters();
  }

  /// <inheritdoc />
  protected override void Dispose(bool disposing)
  {
    if (m_Disposed)
      return;
    if (disposing)
    {
      // Unsubscribe from static event
      Microsoft.Win32.SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged;

      components?.Dispose();
      m_ImgFilterIndicator.Dispose();
    }
    m_Disposed = true;

    base.Dispose(disposing);
  }

  /// <summary>
  /// Measures the required width for a column based on its content and header text.
  /// Uses a sampling strategy to maintain performance in large virtual datasets.
  /// </summary>
  /// <param name="graphics">The graphics context used for text measurement.</param>
  /// <param name="font">The font used to render the cell text.</param>
  /// <param name="maxWidth">The maximum allowed width for the column.</param>
  /// <param name="col">The DataColumn being measured.</param>
  /// <param name="cancellationToken">A token to signal cancellation of the measurement operation.</param>
  /// <param name="valueSelector">A function that extracts the display text from a cell value and indicates if scanning should stop.</param>
  /// <returns>The calculated width in pixels, clamped to <paramref name="maxWidth"/>.</returns>
  private static int MeasureStrings(IDeviceContext graphics, Font font, int maxWidth, DataColumn col, DataRowCollection rows,
     Func<object, (string Text, bool Stop)> valueSelector, CancellationToken cancellationToken)
  {
    const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
    Size measure = new Size(int.MaxValue, int.MaxValue);
    var maxWidthSoFar = TextRenderer.MeasureText(graphics, col.ColumnName, font).Width + 10;
    if (maxWidthSoFar  > maxWidth)
      return maxWidth;
    var maxLength = col.ColumnName.Length; // Fast-path tracking length

    int rowCount = rows.Count;
    if (rowCount == 0) 
      return maxWidthSoFar;

    // Adaptive sampling step: scale interval dynamically so large tables don't crawl
    int step = rowCount switch
    {
      > 100000 => 50,
      > 10000 => 10,
      _ => 1
    };

    int checkedCount = 0;
    int lastIncrease = 0;

    for (int i = 0; i < rowCount; i += step)
    {
      cancellationToken.ThrowIfCancellationRequested();

      if (maxWidthSoFar >= maxWidth)
        return maxWidth;

      var check = valueSelector(rows[i][col]);
      if (check.Stop) break;

      if (!string.IsNullOrEmpty(check.Text))
      {
        // Fast-path optimization: Skip expensive GDI+ measurement if string character length 
        // is shorter than or roughly equal to what we've already measured as maximum.
        // (Adjust multiplier if font is non-monospace and you want absolute precision, 
        // but checking length prevents measuring thousands of tiny strings).
        if (check.Text.Length > maxLength || checkedCount < 50)
        {
          var width = TextRenderer.MeasureText(graphics, check.Text, font, measure, flags).Width + 6;
          if (width > maxWidthSoFar)
          {
            lastIncrease = checkedCount;
            maxWidthSoFar = width;
            maxLength = check.Text.Length;
          }
        }
      }

      checkedCount++;
      // Break out early if we've sampled enough data and haven't found a wider string recently
      if (checkedCount > 1500 || (checkedCount - lastIncrease) > 300)
        break;
    }

    return maxWidthSoFar;
  }

  private void Copy(bool addErrorInfo, bool cutLength)
  {
    try
    {
      var html = new DataGridViewCopyPaste(HtmlStyle);
      html.SelectedDataIntoClipboard(this, addErrorInfo, cutLength, CancellationToken);
    }
    catch (OperationCanceledException)
    {
      Debug.WriteLine("Copy operation was canceled."); // Handled cleanly
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Issue during Copy {ex.Message}");
    }
  }

  /// <summary>
  ///   Shows the pop-up when the user right-clicks a column header
  /// </summary>
  /// <param name="sender">The event source.</param>
  /// <param name="e">
  ///   The <see cref="System.Windows.Forms.DataGridViewCellMouseEventArgs" /> instance containing
  ///   the event data.
  /// </param>
  private void FilteredDataGridView_CellMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
  {
    try
    {
      SetToolStripMenu(e.ColumnIndex, e.RowIndex, e.Button);
      if (e.Button==MouseButtons.Left && e.RowIndex >= 0 && Columns[e.ColumnIndex] is DataGridViewButtonColumn)
        OpenEditor(CurrentCell!);
    }
    catch (Exception ex)
    {
      Debug.WriteLine(ex);
    }
  }

  /// <summary>
  ///   Handles the CellValueNeeded event to provide data for Virtual Mode.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">A <see cref="DataGridViewCellValueEventArgs"/> containing the row and column index.</param>
  /// <remarks>
  ///   This method uses a local reference to the <see cref="DataView"/> to ensure thread safety
  ///   during data swaps and respects current sorting and filtering.
  /// </remarks>
  private void FilteredDataGridView_CellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
  {
    // Do not attempt to provide values if the control is shutting down
    if (IsDisposed)
      return;
    try
    {
      // Capture reference locally to prevent NullReferenceException if the 
      // DataView is replaced by another thread during execution.
      var localView = DataTable.DefaultView;

      if (e.RowIndex < localView.Count && e.ColumnIndex < Columns.Count)
      {
        var dataRow = localView[e.RowIndex].Row; // Get the actual DataRow        
        // Access via the View to respect active Sort and Filter settings
        var propertyName = Columns[e.ColumnIndex].DataPropertyName;

        if (!string.IsNullOrEmpty(propertyName))
        {
          e.Value = dataRow[propertyName];

          // Set the cell-specific error from the DataRow
          Rows[e.RowIndex].Cells[e.ColumnIndex].ErrorText = dataRow.GetColumnError(propertyName);

          // Set the row-level error
          Rows[e.RowIndex].ErrorText = dataRow.RowError;

          if (e.Value is DateTime dateTime)
            e.Value = StringConversion.DisplayDateTime(dateTime, CultureInfo.CurrentCulture);
        }
      }
    }
    catch (Exception ex)
    {
      // Log the error but don't crash the UI thread; Virtual Mode can be sensitive
      // to rapid data changes during background loading.
      Logger.Warning($"Error in CellValueNeeded at Row: {e.RowIndex}, Column: {e.ColumnIndex}", ex);
    }
  }

  /// <summary>
  ///   Handles the ColumnWidthChanged event of the FilteredDataGridView control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">
  ///   The <see cref="System.Windows.Forms.DataGridViewColumnEventArgs" /> instance containing
  ///   the event data.
  /// </param>
  private void FilteredDataGridView_ColumnWidthChanged(object? sender, DataGridViewColumnEventArgs e)
  {
    if (e.Column.Width > (Width * 3) / 4)
      e.Column.Width = (Width * 3) / 4;
  }

  /// <summary>
  ///   Handles the KeyDown event of the mDataGridView control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">
  ///   The <see cref="System.Windows.Forms.KeyEventArgs" /> instance containing the event data.
  /// </param>
  private void FilteredDataGridView_KeyDown(object? sender, KeyEventArgs e)
  {
    if (e.Control && e.KeyCode == Keys.F2)
    {
      OpenEditor(CurrentCell!);
      e.Handled = true;
    }
    else if (e.Control && e.KeyCode == Keys.C)
    {
      Copy(!e.Alt, e.Shift);
      e.Handled = true;
    }
  }

  /// <summary>
  /// Rebuilds all DataGridView columns based on the current DataView, 
  /// determining wrap behavior, button-cell conversion, and width
  /// calculation. Existing column widths are preserved where possible.
  /// </summary>
  private void GenerateDataGridViewColumn()
  {
    // Store old Width
    var oldWidth = new DictionaryIgnoreCase<int>();
    foreach (DataGridViewColumn column in Columns)
    {
      if (!oldWidth.ContainsKey(column.DataPropertyName))
        oldWidth.Add(column.DataPropertyName, column.Width);
    }
    CancellationToken.ThrowIfCancellationRequested();
    // remove all columns
    Columns.Clear();
    m_FilterLogic.Clear();

    var wrapColumns = new List<DataColumn>();
    var showAsButton = new List<DataColumn>();
    // Determine which columns should be wrapped
    // or shown as buttons based on content
    foreach (DataColumn col in DataTable.Columns)
    {
      CancellationToken.ThrowIfCancellationRequested();
      if (col.DataType != typeof(string))
        continue;
      int maxRows = 1000;
      foreach (DataRow row in DataTable.Rows)
      {
        if (--maxRows <= 0)
          break;
        var text = row[col].ToString();
        if (string.IsNullOrWhiteSpace(text))
          continue;
        if (m_ShowButtonAtLength >0 && text.Length > m_ShowButtonAtLength)
        {
          showAsButton.Add(col);
          break;
        }

        if (text.IndexOf('\n') == -1) continue;
        wrapColumns.Add(col);
        break;
      }
    }
    using var graphics = CreateGraphics();
    int minWith = TextRenderer.MeasureText(graphics, "12345678", Font).Width;
    int maxGuidWith = TextRenderer.MeasureText(graphics, "4B3D8135-5EA3-4AFC-A912-A768BDB4795E", Font).Width;
    int maxDecimalWith = TextRenderer.MeasureText(graphics, "123456789.11", Font).Width;

    // Create a new column for each data column,
    // preserving the old width if possible
    foreach (DataColumn col in DataTable.Columns)
    {
      CancellationToken.ThrowIfCancellationRequested();
      var newColumn = (col.DataType == typeof(bool))
             ? new DataGridViewCheckBoxColumn() : showAsButton.Contains(col)
             ? new DataGridViewButtonColumn() as DataGridViewColumn
             : new DataGridViewTextBoxColumn();
      // Make sure we have enough in the Po pup List
      if (col.DataType != typeof(string))
      {
        newColumn.DefaultCellStyle.ForeColor = Color.MidnightBlue;
        newColumn.DefaultCellStyle.Alignment = newColumn.ValueType == typeof(bool)
          ? DataGridViewContentAlignment.MiddleCenter
          : DataGridViewContentAlignment.MiddleRight;
      }
      else
      {
        newColumn.DefaultCellStyle.ForeColor = Color.Black;
        newColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
      }
      newColumn.ValueType = col.DataType;
      newColumn.Name = col.ColumnName;
      newColumn.DataPropertyName = col.ColumnName;
      newColumn.SortMode = DataGridViewColumnSortMode.Programmatic;

      if (wrapColumns.Contains(col))
        newColumn.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
      if (showAsButton.Contains(col))
        newColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

      newColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
      newColumn.Width = oldWidth.TryGetValue(newColumn.DataPropertyName, out var value)
                        ? value : GetColumnWith(graphics, col, DataTable.Rows, minWith, maxGuidWith, maxDecimalWith);

      // The Index does not change when moving or hiding columns DisplayIndex does, though.
      var colIndex = Columns.Add(newColumn);
      m_FilterLogic[colIndex]= new ColumnFilterLogic(col.DataType, col.ColumnName);
    }
  }


  /// <summary>
  ///   Gets the column format.
  /// </summary>
  /// <param name="colIndex">The column index.</param>
  /// <returns></returns>
  private Column? GetColumnFormat(int colIndex)
  {
    // need to map columnIndex to Column Collection
    if (m_FileSetting is null || colIndex < 0 || colIndex > Columns.Count)
      return null;
    return m_FileSetting.ColumnCollection.GetByName(Columns[colIndex].DataPropertyName);
  }

  /// <summary>
  /// Determines an optimal display width for a column by sampling data,
  /// respecting maximum width limits and early termination thresholds for
  /// performance on large datasets.
  /// </summary>
  /// <param name="graphics">The graphics context used for text measurement.</param>
  /// <param name="col">The DataColumn being measured.</param>
  /// <param name="rowCollection">The collection of rows to sample for width calculation.</param>
  /// <param name="minWidth">The minimum allowed width for the column.</param>
  /// <param name="maxGuidWith">The maximum width for GUID columns.</param>
  /// <param name="intDecimalWith">The width for integer and decimal columns.</param>
  private int GetColumnWith(IDeviceContext graphics, DataColumn col, DataRowCollection rowCollection, int minWidth, int maxGuidWith, int intDecimalWith)
  {
    return col.DataType switch
    {
      var t when t == typeof(Guid) => Math.Max(maxGuidWith, TextRenderer.MeasureText(graphics, col.ColumnName, Font).Width +5),
      var t when t == typeof(int) ||
                 t == typeof(long) ||
                 t == typeof(decimal) ||
                 t == typeof(bool) => Math.Max(intDecimalWith, TextRenderer.MeasureText(graphics, col.ColumnName, Font).Width +5),
      var t when t == typeof(DateTime) => MeasureStrings(graphics, Font, Width / 2, col, rowCollection,
        value => (
          (value is DateTime dtm) ? StringConversion.DisplayDateTime(dtm, CultureInfo.CurrentCulture) : string.Empty,
          CancellationToken.IsCancellationRequested), CancellationToken),
      var t when t == typeof(string) =>
        MeasureStrings(graphics, Font, Width / 2, col, rowCollection,
          value =>
          {
            var txt = value.ToString() ?? string.Empty;
            return (txt, CancellationToken.IsCancellationRequested || txt.Length > m_ShowButtonAtLength);
          }, CancellationToken),
      _ => Math.Min(Width / 2, Math.Max(minWidth, TextRenderer.MeasureText(graphics, col.ColumnName, Font).Width +5))

    };
  }

  /// <summary>
  /// Handles custom cell painting including:
  /// <list type="bullet">
  ///   <item>Drawing filter indicator icons in column headers</item>
  ///   <item>Highlighting occurrences of <see cref="HighlightText"/></item>
  ///   <item>Delegating default rendering where appropriate</item>
  /// </list>
  /// </summary>
  private void HighlightCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
  {
    try
    {
      if (e.Graphics == null)
        return;

      if (e.RowIndex== -1 &&  e.ColumnIndex >= 0 && m_FilterLogic[e.ColumnIndex].Active)
      {
        e.Handled = true;
        e.PaintBackground(e.CellBounds, true);

        // Display a Filter Symbol
        var pt = e.CellBounds.Location;
        var offset = e.CellBounds.Width - 26;
        pt.X += offset;
        pt.Y = (e.CellBounds.Height / 2) - 4;
        e.Graphics.DrawImageUnscaled(m_ImgFilterIndicator, pt);
        e.PaintContent(e.CellBounds);
      }

      if (e.RowIndex < 0 || e.ColumnIndex < 0)
        return;
      var val = e.FormattedValue?.ToString() ?? string.Empty;
      if (string.IsNullOrEmpty(val))
        return;

      var nbspIndex = val.IndexOf((char) 0xA0);
      var linefeedIndex = val.IndexOf('\n');
      var highlightIndex = HighlightText.Length > 0
        ? val.IndexOf(HighlightText, StringComparison.InvariantCultureIgnoreCase)
        : -1;

      if (nbspIndex == -1 && highlightIndex == -1)
        return;

      e.Handled = true;
      e.PaintBackground(e.CellBounds, true);

      if (nbspIndex >= 0 && (linefeedIndex == -1 || nbspIndex < linefeedIndex)
                         && e.CellStyle?.Alignment == DataGridViewContentAlignment.MiddleLeft)
      {
        var hlRect = new Rectangle();
        var widthSpace = TextRenderer.MeasureText(e.Graphics, " ", e.CellStyle.Font, e.ClipBounds.Size).Width;
        // Only do this as long the NBSP is before a linefeed
        while (nbspIndex >= 0 && (linefeedIndex == -1 || nbspIndex < linefeedIndex))
        {
          if (linefeedIndex == -1)

            // Middle Alignment (this goes wrong if they have a linefeed)
            hlRect.Y = (e.CellBounds.Top + (e.CellBounds.Height / 2)) - 2;
          else
            hlRect.Y = (e.CellBounds.Top + Font.Height) - 4;

          if (nbspIndex > 0)
            hlRect.X = (e.CellBounds.X
                        + TextRenderer.MeasureText(e.Graphics,
#if NET7_0_OR_GREATER
                            val.AsSpan(0, nbspIndex),
#else
                          val.Substring(0, nbspIndex),
#endif
                            e.CellStyle.Font, e.CellBounds.Size)
                          .Width) - 6;
          else
            hlRect.X = e.CellBounds.X;

          // if we are outside the bound stop
          if (hlRect.X > e.CellBounds.X + e.CellBounds.Width)
            break;

          e.Graphics.DrawLines(new Pen(Brushes.LightSalmon, 2),
          [
            new Point(hlRect.X, e.CellBounds.Bottom - 10), new Point(hlRect.X, e.CellBounds.Bottom - 5),
              new Point(hlRect.X + widthSpace, e.CellBounds.Bottom - 5),
              new Point(hlRect.X + widthSpace, e.CellBounds.Bottom - 10),
          ]);
          nbspIndex = val.IndexOf((char) 0xA0, nbspIndex + 1);
        }
      }

      if (HighlightText.Length > 0
          && (e.CellStyle?.Alignment == DataGridViewContentAlignment.MiddleLeft
              || e.CellStyle?.Alignment == DataGridViewContentAlignment.MiddleRight) && highlightIndex >= 0)
      {
        using var hlBrush = new SolidBrush(Color.MediumSpringGreen);
        var hlRect = new Rectangle();
        while (highlightIndex >= 0 && (linefeedIndex == -1 || highlightIndex < linefeedIndex))
        {
          var highlight = TextRenderer.MeasureText(
            e.Graphics,
#if NET7_0_OR_GREATER
            val.AsSpan(highlightIndex, HighlightText.Length),
#else
              val.Substring(highlightIndex, HighlightText.Length),
#endif
            e.CellStyle.Font,
            e.CellBounds.Size);

          hlRect.Y = e.CellBounds.Y + (e.CellBounds.Height - highlight.Height) / 2;
          hlRect.Height = highlight.Height + 1;
          hlRect.Width = highlight.Width - 6;

          if (e.CellStyle.Alignment == DataGridViewContentAlignment.MiddleLeft)
          {
            if (highlightIndex > 0)
              hlRect.X = (e.CellBounds.X + TextRenderer.MeasureText(
                e.Graphics,
#if NET7_0_OR_GREATER
                val.AsSpan(0, highlightIndex),
#else
              val.Substring(0, highlightIndex),
#endif
                e.CellStyle.Font,
                e.CellBounds.Size).Width) - 4;
            else
              hlRect.X = e.CellBounds.X + 2;
          }
          else
          {
            if (highlightIndex + HighlightText.Length < val.Length)
              hlRect.X = ((e.CellBounds.X + e.CellBounds.Width)
                          - TextRenderer.MeasureText(e.Graphics,
#if NET7_0_OR_GREATER
                            val.AsSpan(highlightIndex + HighlightText.Length),
#else
              val.Substring(highlightIndex + HighlightText.Length),
#endif
                            e.CellStyle.Font, e.CellBounds.Size).Width
                          - hlRect.Width) + 3;
            else
              hlRect.X = (e.CellBounds.X + e.CellBounds.Width) - hlRect.Width - 4;
          }

          e.Graphics.FillRectangle(hlBrush, hlRect);
          highlightIndex = val.IndexOf(
            HighlightText,
            highlightIndex + HighlightText.Length,
            StringComparison.InvariantCultureIgnoreCase);
        }
      }

      // paint the content as usual
      e.PaintContent(e.CellBounds);
    }
    catch (Exception ex)
    {
      try { Logger.Warning(ex, "mainDataGridView painting failed"); }
      catch
      {
        // ignored
      }
      e.Handled = false;
    }
  }

  private void OpenColumnsDialog(object? sender, EventArgs e)
  {
    this.RunWithHourglass(() =>
    {
      // This does not work properly
      var filterExpression = GetFilterExpression(m_MenuItemColumnIndex);
      using var filterPopup = new FromColumnsFilter(Columns,
        DataTable.Select(filterExpression) ?? Array.Empty<DataRow>(),
        m_FilterLogic.Where(x => x.Value.Active).Select(x => x.Key),
        DataLoaded);
      if (filterPopup.ShowDialog() == DialogResult.OK)
        SetRowHeight();
    });
  }

  private void OpenEditor(DataGridViewCell cell)
  {
    try
    {
      using var frm = new FormTextDisplay(cell.Value?.ToString() ?? string.Empty);

      // ReSharper disable once LocalizableElement
      frm.Text = $"{Columns[cell.ColumnIndex].DataPropertyName} - Row {cell.OwningRow?.Index + 1:D}";
      frm.SaveAction = s =>
      {
        if (s.Equals(cell.Value))
          return;
        cell.Value = s;
        cell.ErrorText = CurrentCell?.ErrorText.AddMessage(
          "Value was modified".AddWarningId());
      };
      frm.ShowWithFont(this, true);
    }
    catch (Exception ex)
    {
      Extensions.ShowError(ex);
    }
  }

  private void OpenFilterDialog(object? sender, EventArgs e)
  {
    if (!DataLoaded &&
        MessageBox.Show("Some data is not yet loaded from file.\nOnly already processed data will be used.",
          "Incomplete data", MessageBoxButtons.OKCancel, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1,
          3) == DialogResult.Cancel)
      return;

    this.RunWithHourglass(() =>
    {
      var filter = m_FilterLogic[m_MenuItemColumnIndex];
      var filterExpression = GetFilterExpression(m_MenuItemColumnIndex);
      var data = DataTable.Select(filterExpression).Select(x => x[m_MenuItemColumnIndex]).ToArray();
      using var filterPopup = new FromRowsFilter(filter, data, 22);
      if (filterPopup.ShowDialog() == DialogResult.OK)
      {
        ApplyFilters();
        contextMenuStripCell.Close();
        contextMenuStripHeader.Close();
      }
    });
  }

  /// <summary>
  /// Applies font changes to all relevant DataGridView style sections so
  /// the control visually remains consistent when the base font changes.
  /// </summary>
  private void PassOnFontChanges(object? sender, EventArgs e)
  {
    this.SafeInvoke(() =>
    {
      DefaultCellStyle.Font = Font;
      ColumnHeadersDefaultCellStyle.Font = Font;
      RowHeadersDefaultCellStyle.Font = Font;
    });
  }
  private static int m_DefaultRowHeight = -1;

  private void SetRowHeight()
  {
    try
    {
      var textColumns = Columns.Cast<DataGridViewColumn>()
          .Where(column => column.Visible && column.ValueType == typeof(string))
          .ToArray();

      if (textColumns.Length == 0) return;

      int GetOptimizedDesiredRowHeight(int rowIndex)
      {
        if (m_DefaultRowHeight == -1)
          m_DefaultRowHeight = RowTemplate.Height > 0 ? RowTemplate.Height : 22;

        // Fetch the DataRowView directly, respecting current sorting and filtering
        var rowView = DataTable.DefaultView[rowIndex];

        // Fast check: look for newlines using a standard loop to avoid LINQ allocation overhead
        foreach (var column in textColumns)
        {
          var cellValue = rowView[column.DataPropertyName];
          if (cellValue is string text && !string.IsNullOrEmpty(text))
          {
            // Check for explicit newlines
            if (text.IndexOf('\n') != -1)
              return m_DefaultRowHeight * 2;
          }
        }
        return m_DefaultRowHeight;
      }

      int firstVisible = FirstDisplayedScrollingRowIndex;
      int visibleCount = DisplayedRowCount(true);

      if (firstVisible < 0 || visibleCount <= 0) return;

      int maxRowIndex = Math.Min(firstVisible + visibleCount, RowCount);

      for (int rowIndex = firstVisible; rowIndex < maxRowIndex; rowIndex++)
      {
        // Check if we already cached this row's height
        // Compute it once and store it in the cache
        var desiredHeight = GetOptimizedDesiredRowHeight(rowIndex);
        var row = Rows[rowIndex];
        if (row.Height != desiredHeight)
          row.Height = desiredHeight;
      }
    }
    catch (Exception ex)
    {
      Logger.Warning("Error in SetRowHeight ", ex);
    }
  }

  /// <summary>
  ///   Called when the preferences are changed by a user. In case the Local was changed, we need
  ///   to clear the cache so date and number are displayed correctly again
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">
  ///   The <see cref="Microsoft.Win32.UserPreferenceChangedEventArgs" /> instance containing the
  ///   event data.
  /// </param>
#if !NETFRAMEWORK
  [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif

  private static void SystemEvents_UserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
  {
    if (e.Category == Microsoft.Win32.UserPreferenceCategory.Locale)
      CultureInfo.CurrentCulture.ClearCachedData();
  }
  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemCF control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="System.EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemCF_Click(object? sender, EventArgs e)
  {
    try
    {
      var columnFormat = GetColumnFormat(m_MenuItemColumnIndex);
      if (columnFormat is null)
        return;
      if (m_FileSetting != null && FillGuessSettings != null)
      {

        using var form = new FormColumnUiRead(columnFormat, m_FileSetting, FillGuessSettings,
          false, false);

        if (form.ShowWithFont(this, true) == DialogResult.Cancel ||
            // If there are no changes do nothing
            (
              columnFormat.Ignore == form.UpdatedColumn.Ignore
              && columnFormat.TimePart  == form.UpdatedColumn.TimePart
              && columnFormat.TimePartFormat  == form.UpdatedColumn.TimePartFormat
              && columnFormat.TimeZonePart  == form.UpdatedColumn.TimeZonePart
              && columnFormat.ValueFormat.Equals(form.UpdatedColumn.ValueFormat))
            )
        {
          return;
        }

        // Update the columns  This will raise ColumnCollectionOnCollectionChanged twice...      
        m_FileSetting.ColumnCollection.Remove(columnFormat);
        m_FileSetting.ColumnCollection.Add(form.UpdatedColumn);

        // Handle Filter in case of Type change
        if (form.UpdatedColumn.ValueFormat.DataType != columnFormat.ValueFormat.DataType)
          m_FilterLogic.Remove(m_MenuItemColumnIndex);
      }
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Error in ToolStripMenuItemCF_Click {ex.Message}");
    }
  }
  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemCopy control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemCopy_Click(object? sender, EventArgs e) => Copy(false, false);

  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemCopyError control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemCopyError_Click(object? sender, EventArgs e) => Copy(true, false);

  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemFilterRemoveAll control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemFilterRemoveAll_Click(object? sender, EventArgs e) => RemoveAllFilter();

  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemFilterRemove control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemFilterRemoveOne_Click(object? sender, EventArgs? e)
  {
    try
    {
      var filterLogic = m_FilterLogic[m_MenuItemColumnIndex];
      if (!filterLogic.Active)
        return;

      filterLogic.Active = false;
      ApplyFilters();
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Issue during ToolStripMenuItemFilterRemoveOne_Click {ex.Message}");
    }
  }

  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemFilterValue control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemFilterValue_Click(object? sender, EventArgs e) => FilterCurrentCell();

  private void ToolStripMenuItemFreeze_Click(object? sender, EventArgs e) =>
    SetColumnFrozen(m_MenuItemColumnIndex, !Columns[m_MenuItemColumnIndex].Frozen);

  private void ToolStripMenuItemHideThisColumn_Click(object? sender, EventArgs e)
  {
    try
    {
      if (!Columns.Cast<DataGridViewColumn>().Any(col => col.Visible && col.Index != m_MenuItemColumnIndex)) return;
      Columns[m_MenuItemColumnIndex].Visible = false;
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Issue during ToolStripMenuItemHideThisColumn_Click {ex.Message}");
    }
  }

  private void ToolStripMenuItemOpenEditor_Click(object? sender, EventArgs e)
  {
    try
    {
      OpenEditor(CurrentCell!);
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Issue during ToolStripMenuItemFilterRemoveOne_Click {ex.Message}");
    }
  }

  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemSortAscending control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemSortAscending_Click(object? sender, EventArgs e) =>

    // Column was set on showing context menu
    Sort(Columns[m_MenuItemColumnIndex], ListSortDirection.Ascending);

  /// <summary>
  ///   Handles the Click event of the toolStripMenuItemSortDescending control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="EventArgs" /> instance containing the event data.</param>
  private void ToolStripMenuItemSortDescending_Click(object? sender, EventArgs e) =>

    // Column was set on showing context menu
    Sort(Columns[m_MenuItemColumnIndex], ListSortDirection.Descending);

  private void ToolStripMenuItemSortRemove_Click(object? sender, EventArgs e)
  {
    DataTable.DefaultView.Sort = string.Empty;
    foreach (DataGridViewColumn col in Columns)
      col.HeaderCell.SortGlyphDirection = SortOrder.None;
    Invalidate();
  }
}