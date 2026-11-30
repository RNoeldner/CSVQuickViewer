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
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CsvTools;

/// <inheritdoc cref="UserControl" />
/// <summary>
///   Windows from to show detail information for a dataTable
/// </summary>
public sealed partial class DetailControl : UserControl
{
  /// <summary>
  /// Async Action to be invoked when Display Source Button is pressed
  /// </summary>
  public Func<CancellationToken, Task>? DisplaySourceAsync;

  /// <summary>
  /// Async Action to be invoked when Write File Button is pressed
  /// </summary>
  public Func<CancellationToken, IFileReader, Task>? WriteFileAsync;
  // 0.4s pause before auto-acceleration
  private const int initialDelay = 400;
  // Cap the jump size at 400 rows
  private const int maxJumpDistance = 400;
  // ~6.6 jumps per second (150ms)
  private const int repeatInterval = 150;

  // Token source for managing cancellation of longer running search operations to ensure
  // responsiveness when users initiate new searches or close the control.
  private readonly CancellationTokenSource m_ControlCancellation = new CancellationTokenSource();

  // Storing foundCells cells for search next / previous  
  private readonly SteppedDataTableLoader m_SteppedDataTableLoader;
  private readonly IList<ToolStripItem> m_ToolStripItemsToMove;
  private readonly ICollection<string> m_UniqueFieldName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  private ToolStripButton? m_ActiveNavButton;
  private FilterDataTable? m_FilterDataTable;
  private FormDuplicatesDisplay? m_FormDuplicatesDisplay;
  private FormShowMaxLength? m_FormShowMaxLength;
  private FormUniqueDisplay? m_FormUniqueDisplay;
  private FormHierarchyDisplay? m_HierarchyDisplay;
  private bool m_IsLoadingBatch;
  private bool m_IsSearching;
  private int m_JumpDistance = 1;
  private bool m_MenuDown;
  private bool m_SelfOpenedDataTable;
  private bool m_ShowButtons = true;
  private bool m_ShowFilter = true;
  private bool m_UpdateVisibility = true;

  public DetailControl()
  {
    InitializeComponent();
    m_SteppedDataTableLoader = new SteppedDataTableLoader();

    m_ToolStripItemsToMove = new List<ToolStripItem>()
    {
      toolStripComboBoxFilterType,
      toolStripButtonUniqueValues,
      toolStripButtonDuplicates,
      toolStripButtonHierarchy,
      toolStripButtonColumnLength,
      toolStripButtonSource,
      toolStripButtonStore,
    };
    if (LicenseManager.UsageMode == LicenseUsageMode.Designtime)
    {
      timerVisibility.Enabled = false;
      timerLoadRemain.Enabled = false;
      navRepeatTimer.Enabled = false;
      navInputTimer.Enabled = false;
      return;
    }

    mainDataGridView.CancellationToken = m_ControlCancellation.Token;
    mainDataGridView.Scroll += OnDataGridViewScroll;
    mainDataGridView.SelectionChanged += UpdateNavigationUi;
    mainDataGridView.RowCountChanged +=  UpdateNavigationUi;

    // Configure the debounce timer (1000ms = 1 second)
    navInputTimer.Interval = 1000;
    navInputTimer.Tick += (s, e) => { navInputTimer.Stop(); ProcessManualNavigation(); };
    // Wire up events for the position textbox
    toolStripTextBoxPosition.TextChanged += (s, e) => { navInputTimer.Stop(); navInputTimer.Start(); };
    toolStripTextBoxPosition.KeyDown += ToolStripTextBoxPos_KeyDown;
  }

  /// <summary>
  ///   AlternatingRowDefaultCellStyle of data grid
  /// </summary>
  [Browsable(true)]
  [TypeConverter(typeof(DataGridViewCellStyleConverter))]
  [Category("Appearance")]
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public DataGridViewCellStyle AlternatingRowDefaultCellStyle
  {
    // ReSharper disable once UnusedMember.Global : Needed for Forms Designer
    get => mainDataGridView.AlternatingRowsDefaultCellStyle;
    set => mainDataGridView.AlternatingRowsDefaultCellStyle = value;
  }

  /// <summary>
  ///   Allows setting the data table, make sure you call
  ///   RefreshDisplay after setting the DataTable to update the display
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  public DataTable DataTable
  {
    get => mainDataGridView.DataTable;
    private set
    {
      if (mainDataGridView.DataTable == value)
        return;
      if (m_SelfOpenedDataTable)
      {
        var oldDt = mainDataGridView.DataTable;
        mainDataGridView.DataTable= value;
        oldDt.Dispose();
      }
      else
      {
        mainDataGridView.DataTable= value;
      }

      m_SelfOpenedDataTable =false;
      m_FilterDataTable?.Dispose();
      m_FilterDataTable = new FilterDataTable(value);
    }
  }

  /// <summary>
  ///   DefaultCellStyle of data grid
  /// </summary>
  [Browsable(true)]
  [TypeConverter(typeof(DataGridViewCellStyleConverter))]
  [Category("Appearance")]
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public DataGridViewCellStyle DefaultCellStyle
  {
    // ReSharper disable once UnusedMember.Global
    get => mainDataGridView.DefaultCellStyle;
    set => mainDataGridView.DefaultCellStyle = value;
  }

  public bool EndOfFile => m_SteppedDataTableLoader.EndOfFile;

  /// <summary>
  ///   A File Setting
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public FillGuessSettings? FillGuessSettings
  {
    get => mainDataGridView.FillGuessSettings;
    set => mainDataGridView.FillGuessSettings = value;
  }

  /// <summary>
  /// Sets the number of columns to freeze at the left of the grid based on display order.
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public int FrozenColumns
  {
    get => mainDataGridView.FrozenColumns;
    set => mainDataGridView.FrozenColumns = value;
  }

  /// <summary>
  ///   Gets or sets the HTML style.
  /// </summary>
  /// <value>The HTML style.</value>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
  [EditorBrowsable(EditorBrowsableState.Never)]
  [Bindable(false)]
  [Browsable(false)]
  public HtmlStyle HtmlStyle { get => mainDataGridView.HtmlStyle; set => mainDataGridView.HtmlStyle = value; }

  /// <summary>
  ///   General Setting that determines if the menu is display in the bottom of a detail control
  /// </summary>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public bool MenuDown
  {
    // ReSharper disable once UnusedMember.Global : Needed for Forms Designer
    get => m_MenuDown;
    set
    {
      if (m_MenuDown == value) return;
      m_MenuDown = value;
      m_UpdateVisibility = true;
    }
  }

  /// <summary>
  ///   Gets or sets a value indicating whether this is a read only.
  /// </summary>
  [Browsable(true)]
  [DefaultValue(false)]
  [Category("Behavior")]
  public bool ReadOnly
  {
    get => mainDataGridView.ReadOnly;
    set
    {
      if (mainDataGridView.ReadOnly == value)
        return;
      mainDataGridView.ReadOnly = value;
      mainDataGridView.AllowUserToAddRows = !value;
      mainDataGridView.AllowUserToDeleteRows = !value;
    }
  }

  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public string SearchText
  {
    get => searchControl.SearchText;
    set => searchControl.SearchText = value;
  }

  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  [Bindable(false)]
  [Browsable(true)]
  [Category("Appearance")]
  [DefaultValue(500)]
  public int ShowButtonAtLength
  {
    get => mainDataGridView.ShowButtonAtLength;
    set => mainDataGridView.ShowButtonAtLength = value;
  }

  /// <summary>
  ///   Gets or sets a value indicating whether to allow filtering.
  /// </summary>
  [Browsable(true)]
  [DefaultValue(true)]
  [Category("Appearance")]
  public bool ShowFilter
  {
    get => m_ShowFilter;
    set
    {
      if (m_ShowFilter == value)
        return;
      m_ShowFilter = value;
      m_UpdateVisibility = true;
    }
  }

  /// <summary>
  ///   Gets or sets a value indicating whether to show buttons.
  /// </summary>
  [Browsable(true)]
  [DefaultValue(true)]
  [Category("Appearance")]
  public bool ShowInfoButtons
  {
    get => m_ShowButtons;
    set
    {
      if (m_ShowButtons == value)
        return;
      m_ShowButtons = value;
      m_UpdateVisibility = true;
    }
  }

  /// <summary>
  ///   Sets the name of the unique field.
  /// </summary>
  /// <value>The name of the unique field.</value>
  [DesignerSerializationVisibility(DesignerSerializationVisibility.Content)]
  public IEnumerable<string>? UniqueFieldName
  {
    get => m_UniqueFieldName;
    set
    {
      m_UniqueFieldName.Clear();
      // in case we do not have unique names and the table is not loaded, do nothing
      if (value?.Any() != true)
        return;
      foreach (var name in value)
        m_UniqueFieldName.Add(name);
    }
  }

  public void AddToolStripItem(int index, ToolStripItem item)
  {
    if (item is null)
      throw new ArgumentNullException(nameof(item));
    if (!m_ToolStripItemsToMove.Contains(item))
    {
      if (index >= m_ToolStripItemsToMove.Count)
        m_ToolStripItemsToMove.Add(item);
      else
        m_ToolStripItemsToMove.Insert(index, item);
      m_UpdateVisibility = true;
    }
  }

  /// <summary>
  /// Asynchronously finds the next or previous occurrence of the search text.
  /// </summary>
  /// <param name="forward">True to search forward; false to search backward.</param>
  public async Task FindNextAsync(bool forward)
  {
    // If a search is already running, do nothing and return
    if (m_IsSearching)
      return;
    // Use the class-level CancellationToken that is disposed with the control
    var token = m_ControlCancellation.Token;
    string searchText = searchControl.SearchText;
    mainDataGridView.HighlightText = searchText;

    if (string.IsNullOrWhiteSpace(searchText))
      return;
    try
    {
      m_IsSearching = true;
      await searchControl.RunWithHourglassAsync(async () =>
      {
        // 1. Get the current View (which already has sorting/filtering applied)
        var view = mainDataGridView.DataTable.DefaultView;
        int totalRows = view.Count;
        if (totalRows == 0) return;

        // 2. Pre-cache column metadata to avoid repeated UI lookups in the loop
        var columnMap = mainDataGridView.Columns.Cast<DataGridViewColumn>()
            .Where(c => c.Visible && !string.IsNullOrEmpty(c.DataPropertyName))
            .OrderBy(c => c.DisplayIndex)
            .Select(c => new
            {
              c.Index,
              c.DataPropertyName,
              c.DefaultCellStyle.Format,
            }).ToList();

        if (columnMap.Count == 0) return;

        // 3. Determine starting positions
        int startRow = mainDataGridView.CurrentCell?.RowIndex ?? 0;
        int currentVisibleColIdx = columnMap.FindIndex(c => c.Index == (mainDataGridView.CurrentCell?.ColumnIndex ?? -1));
        int totalCells = totalRows * columnMap.Count;

        // 4. Iterate through data
        for (int i = 1; i <= totalCells; i++)
        {
          // Check if search is still valid (not canceled and search box still visible)
          if (!searchControl.Visible)
            break;
          int step = forward ? i : -i;
          int flatIdx = (currentVisibleColIdx + step) % totalCells;
          if (flatIdx < 0) flatIdx += totalCells;

          int rowOffset = flatIdx / columnMap.Count;
          int colMapIdx = flatIdx % columnMap.Count;

          int targetRow = (startRow + rowOffset) % totalRows;
          var colInfo = columnMap[colMapIdx];

          // 5. High-speed Value Extraction
          var rawValue = view[targetRow][colInfo.DataPropertyName];
          if (rawValue == null || rawValue == DBNull.Value)
            continue;

          // Get the text that is displayed in the cell,
          // applying formatting for DateTime and IFormattable types
          string formattedValue;
          if (rawValue is DateTime dateTime)
            formattedValue=StringConversion.DisplayDateTime(dateTime, CultureInfo.CurrentCulture);
          else if (rawValue is IFormattable formattable && !string.IsNullOrWhiteSpace(colInfo.Format))
            formattedValue=formattable.ToString(colInfo.Format, formatProvider: null);
          else
            formattedValue=rawValue.ToString() ?? string.Empty;

          // 6. Check for match
          if (formattedValue.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) != -1)
          {
            var cell = mainDataGridView.Rows[targetRow].Cells[colInfo.Index];
            SetCurrentCell(cell);
            return;
          }
          // 7. Responsive yielding
          if (i % 500 == 0)
          {
            token.ThrowIfCancellationRequested();
            await Task.Delay(1, token);
          }
        }
      });
    }
    catch (OperationCanceledException)
    {
      // Gracefully handle the task being canceled via m_ControlCancellation
    }
    finally
    {
      // 3. Always release the lock so the next search can start (unless disposed)
      m_IsSearching = false;
    }
  }

  public string GetViewStatus() => mainDataGridView.GetViewStatus;

  /// <summary>
  /// Asynchronously loads a data table into the detail control and updates the display.
  /// </summary>
  /// <param name="value">The dataTable to display</param>
  /// <param name="filterType">Specifies the filter type to apply when refreshing the display.</param>
  /// <param name="cancellationToken">
  /// A token that can be used to cancel the read operation.
  /// Implementations should observe this token and stop reading promptly when cancellation is requested.
  /// </param>
  public async Task LoadDataTableAsync(DataTable value, RowFilterTypeEnum filterType, CancellationToken cancellationToken)
  {
    DataTable= value;
    await RefreshDisplayAndFilterAsync(filterType, cancellationToken);
  }

  /// <summary>
  /// Asynchronously loads a CSV or data setting into the detail control and updates the display.
  /// Optionally triggers background loading of remaining data if <paramref name="autoLoad"/> is true.
  /// </summary>
  /// <param name="fileSetting">The file setting describing the source and format of the data.</param>
  /// <param name="durationInitial">The initial duration used for stepped loading operations.</param>
  /// <param name="autoLoad">
  /// If true, automatically triggers loading of remaining data in the background after the initial load
  /// with a short delay to ensure the control has finished rendering.
  /// </param>
  /// <param name="filterType">Specifies the filter type to apply when refreshing the display.</param>
  /// <param name="progress">A progress reporter to receive progress updates during loading.</param>
  /// <remarks>
  /// The background load triggered by <paramref name="autoLoad"/> is asynchronous but intentionally not awaited,
  /// allowing it to run without blocking the UI. A 500ms delay ensures the UI is ready before starting the background load.
  /// </remarks>
  public async Task<bool> LoadSettingAsync(IFileSetting fileSetting, TimeSpan durationInitial, bool autoLoad,
    RowFilterTypeEnum filterType, IProgressWithCancellation progress)
  {
    // Need to set FileSetting so we can change Formats
    mainDataGridView.FileSetting = fileSetting;
    toolStripComboBoxFilterType.Enabled = false;
    toolStripTextBoxTotal.Text = " loading...";
    var dataTable = await m_SteppedDataTableLoader.StartAsync(fileSetting, durationInitial, progress);
    if (progress.CancellationToken.IsCancellationRequested)
      return false;
    await LoadDataTableAsync(dataTable, filterType, progress.CancellationToken);
    // Set SelfOpenedDataTable only after LoadDataTableAsync
    m_SelfOpenedDataTable = true;
    timerLoadRemain.Enabled = !m_SteppedDataTableLoader.EndOfFile && autoLoad;
    return m_SteppedDataTableLoader.EndOfFile;
  }

  public void ReStoreViewSetting(string fileName) => mainDataGridView.ReStoreViewSetting(fileName);

  /// <summary>
  /// Set a filter on a data column
  /// </summary>
  /// <param name="dataColumnName">The name of the data column</param>
  /// <param name="op">The operator for the filter e.G. =</param>
  /// <param name="value">The value to compare to</param>
  // ReSharper disable once UnusedMember.Global
  public void SetFilter(string dataColumnName, string op, object value)
  {
    try
    {
      var col = GetViewColumn(dataColumnName);
      if (col is null) return;

      var columnFilters = mainDataGridView.GetColumnFilter(col.Index);
      columnFilters.Operator = op;
      if (value is DateTime dateTime)
        columnFilters.ValueDateTime = dateTime;
      else
        columnFilters.ValueText = Convert.ToString(value) ?? string.Empty;
      columnFilters.ApplyFilter();
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Processing Filter {ex.Message}");
    }
  }

  public void SetViewStatus(string newStatus) => mainDataGridView.SetViewStatus(newStatus);

  /// <summary>
  /// Sort the data by this column ascending
  /// </summary>
  /// <param name="dataColumnName">The name of the data column</param>
  /// <param name="direction">Direction for sorting, by default it is Ascending</param>
  public void Sort(string dataColumnName, ListSortDirection direction = ListSortDirection.Ascending)
  {
    try
    {
      mainDataGridView.SafeBeginInvoke(
        () =>
        {
          var col = GetViewColumn(dataColumnName);
          if (col != null)
            mainDataGridView.Sort(col, direction);
        }
      );
    }
    catch (Exception ex)
    {
      Debug.WriteLine($"Processing Sorting {ex.Message}");
    }
  }

  /// <inheritdoc />
  protected override void Dispose(bool disposing)
  {
    try
    {
      if (disposing)
      {
        m_ControlCancellation.Dispose();
        components?.Dispose();
        m_FilterDataTable?.Dispose();
        m_FormShowMaxLength?.Dispose();
        m_FormDuplicatesDisplay?.Dispose();
        m_FormUniqueDisplay?.Dispose();
        m_HierarchyDisplay?.Dispose();
        m_SteppedDataTableLoader?.Dispose();
        if (m_SelfOpenedDataTable)
          mainDataGridView.DataTable.Dispose();
      }
      base.Dispose(disposing);
    }
    catch
    {
      // ignore
    }
  }

  protected override void OnHandleDestroyed(EventArgs e)
  {
    try
    {
      base.OnHandleDestroyed(e);
      // Trigger cancellation as soon as the UI handle is gone
      // This stops FindNextAsync and LoadBatch immediately.
      m_ControlCancellation.Cancel();
    }
    catch
    {
      // ignore
    }
  }

  /// <summary>
  ///   Handles the Click event of the buttonTableSchema control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="System.EventArgs" /> instance containing the event data.</param>
  private void ButtonColumnLength_Click(object? sender, EventArgs e)
  {
    if (CancelMissingData()) return;
    toolStripButtonColumnLength.RunWithHourglass(() =>
    {
      var visible = mainDataGridView.Columns.Cast<DataGridViewColumn>()
        .Where(col => col.Visible && !string.IsNullOrEmpty(col.DataPropertyName)).OrderBy(col => col.DisplayIndex)
        .Select(col => col.DataPropertyName).ToList();
      m_FormShowMaxLength?.Close();
      m_FormShowMaxLength =
        new FormShowMaxLength(mainDataGridView.DataTable, mainDataGridView.DataTable.Select(mainDataGridView.CurrentFilter), visible,
          HtmlStyle);
      m_FormShowMaxLength.ShowWithFont(this);
      m_FormShowMaxLength.FormClosed += (o, formClosedEventArgs) =>
        this.SafeBeginInvoke(() => toolStripButtonColumnLength.Enabled = true);
    }, ParentForm!);
  }

  /// <summary>
  ///   Handles the Click event of the duplicate control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="System.EventArgs" /> instance containing the event data.</param>
  private void ButtonDuplicates_Click(object? sender, EventArgs e)
  {
    if (CancelMissingData()) return;
    toolStripButtonDuplicates.RunWithHourglass(() =>
    {
      var columnName = mainDataGridView.CurrentCell != null
        ? mainDataGridView.Columns[mainDataGridView.CurrentCell.ColumnIndex].Name
        : mainDataGridView.Columns[0].Name;

      m_FormDuplicatesDisplay?.Close();
      m_FormDuplicatesDisplay =
        new FormDuplicatesDisplay(mainDataGridView.DataTable.Clone(), mainDataGridView.DataTable.Select(mainDataGridView.CurrentFilter),
            columnName, HtmlStyle)
        { Icon = ParentForm?.Icon };
      m_FormDuplicatesDisplay.ShowWithFont(this);
      m_FormDuplicatesDisplay.FormClosed +=
        (o, formClosedEventArgs) => this.SafeBeginInvoke(() => toolStripButtonDuplicates.Enabled = true);
    }, ParentForm!);
  }

  /// <summary>
  ///   Handles the Click event of the buttonHierarchy control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="System.EventArgs" /> instance containing the event data.</param>
  private void ButtonHierarchy_Click(object? sender, EventArgs e)
  {
    if (CancelMissingData()) return;
    toolStripButtonHierarchy.RunWithHourglass(() =>
    {
      m_HierarchyDisplay?.Close();
      m_HierarchyDisplay =
        new FormHierarchyDisplay(mainDataGridView.DataTable.Clone(), mainDataGridView.DataTable.Select(mainDataGridView.CurrentFilter),
            HtmlStyle)
        { Icon = ParentForm?.Icon };
      m_HierarchyDisplay.ShowWithFont(this);
      m_HierarchyDisplay.FormClosed += (o, formClosedEventArgs) =>
        this.SafeBeginInvoke(() => toolStripButtonHierarchy.Enabled = true);
    }, ParentForm!);
  }

  /// <summary>
  ///   Handles the Click event of the buttonValues control.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">The <see cref="System.EventArgs" /> instance containing the event data.</param>
  private void ButtonUniqueValues_Click(object? sender, EventArgs e)
  {
    if (CancelMissingData()) return;
    toolStripButtonUniqueValues.RunWithHourglass(() =>
    {
      var columnName = mainDataGridView.CurrentCell != null
        ? mainDataGridView.Columns[mainDataGridView.CurrentCell.ColumnIndex].Name
        : mainDataGridView.Columns[0].Name;
      m_FormUniqueDisplay?.Close();
      m_FormUniqueDisplay = new FormUniqueDisplay(mainDataGridView.DataTable.Clone(),
        mainDataGridView.DataTable.Select(mainDataGridView.CurrentFilter),
        columnName, HtmlStyle);
      m_FormUniqueDisplay.ShowWithFont(this);
    }, ParentForm!);
  }

  private bool CancelMissingData()
  {
    if (mainDataGridView.Columns.Count <= 0)
      return true;

    if (EndOfFile)
      return false;

    var result = MessageBox.Show(
      "Some data is not yet loaded from file.\nOnly already processed data will be used.",
      "Data", MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
      MessageBoxDefaultButton.Button1, 3);
    return result == DialogResult.Cancel;
  }

  private void DetailControl_FontChanged(object? sender, EventArgs e)
  {
    this.SafeInvoke(() =>
    {
      mainDataGridView.Font = Font;
      toolStripNavigation.Font = Font;
      toolStripTop.Font = Font;
      ToolStripTextBoxTotal_TextChanged(this, EventArgs.Empty);
    });
  }

  /// <summary>
  /// Handles control-level keyboard shortcuts for search navigation and visibility.
  /// Supports Developer standards (F3/Shift+F3), Grid standards (Alt+N/Alt+P),
  /// and common Find behaviors (Ctrl+F).
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">A <see cref="KeyEventArgs"/> containing the key data.</param>
  private async void DetailControl_KeyDown(object? sender, KeyEventArgs e)
  {
    // Handle Ctrl+F, F3, or Alt+N (Search / Search Next) 
    if ((e.Control && e.KeyCode == Keys.F) ||
                        (e.KeyCode == Keys.F3 && !e.Shift && !e.Control && !e.Alt) ||
                        (e.Alt && e.KeyCode == Keys.N))
    {
      e.Handled = true;
      e.SuppressKeyPress = true; // Prevents the 'ding' sound

      if (!searchControl.Visible)
      {
        searchControl.Visible = true;
        searchControl.Focus();
      }
      else
      {
        // If already open and has text, jump to next occurrence
        await FindNextAsync(forward: true);
      }
      return;
    }

    // Handle Shift+F3 or Alt+P (Search Previous)
    if (searchControl.Visible  && ((e.Shift && e.KeyCode == Keys.F3) ||
                            (e.Alt && e.KeyCode == Keys.P)))
    {
      e.Handled = true;
      e.SuppressKeyPress = true;
      await FindNextAsync(forward: false);
    }
  }

  /// <summary>
  /// Occurs when the <see cref="Parent"/> property of the control is changed (e.g., when the control is added to a form).
  /// Used to configure the parent <see cref="Form"/> to support global keyboard shortcuts.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">An <see cref="EventArgs"/> containing the event data.</param>
  private void DetailControl_ParentChanged(object sender, EventArgs e)
  {
    var frm = ParentForm;
    if (frm is null)
      return;
    if (!frm.KeyPreview)
    {
      frm.KeyPreview = true;
      frm.KeyDown += DetailControl_KeyDown;
    }
    Font = frm.Font;
  }

  /// <summary>
  /// Handles the Click event for the Display Source button.
  /// Invokes the <see cref="DisplaySourceAsync"/> delegate to show the raw data source.
  /// </summary>
  /// <param name="sender">The source of the event.</param>
  /// <param name="e">An <see cref="EventArgs"/> containing the event data.</param>
  private async void DisplaySource_Click(object sender, EventArgs e)
  {
    if (DisplaySourceAsync == null)
      return;
    var frm = ParentForm;
    if (frm is null)
      return;
    await toolStripButtonSource.RunWithHourglassAsync(async () =>
      await DisplaySourceAsync.Invoke(m_ControlCancellation.Token), frm);
  }

  /// <summary>
  /// Retrieves the current filter expression applied to the data view.
  /// </summary>
  /// <returns>
  /// A <see cref="string"/> representing the active filter expression;
  /// returns an empty string or null if no filter is currently applied.
  /// </returns>
  /// <remarks>
  /// This value is typically synchronized with the <see cref="DataTable.DefaultView"/>'s RowFilter
  /// property to ensure the UI and data layer remain consistent.
  /// </remarks>
  private RowFilterTypeEnum GetCurrentRowFilterType()
  {
    // 1. Get the text from the UI safely
    string selectedText = string.Empty;
    this.SafeBeginInvoke(() => selectedText = toolStripComboBoxFilterType?.SelectedItem?.ToString() ?? string.Empty);

    if (!string.IsNullOrEmpty(selectedText))
    {
      // 2. Lookup: Compare selected text against all Enum ShortDescriptions
      foreach (RowFilterTypeEnum val in Enum.GetValues(typeof(RowFilterTypeEnum)))
      {
        if (selectedText.IndexOf(val.ShortDescription(), StringComparison.OrdinalIgnoreCase)!=-1)
          return val;
      }
    }
    // 3. Fallback
    return RowFilterTypeEnum.All;
  }

  private DataGridViewColumn? GetViewColumn(string dataColumnName) =>
      mainDataGridView.Columns.Cast<DataGridViewColumn>()
      .FirstOrDefault(col => col.DataPropertyName.Equals(dataColumnName, StringComparison.OrdinalIgnoreCase));

  private void JumpToRow(int rowIndex)
  {
    if (rowIndex < 0 || rowIndex >= mainDataGridView.RowCount) return;

    var colIndex = mainDataGridView.CurrentCell?.ColumnIndex ?? 0;
    // Reuse your existing SetCurrentCell logic which handles scrolling visibility
    SetCurrentCell(mainDataGridView.Rows[rowIndex].Cells[colIndex]);
  }

  /// <summary>
  /// Asynchronously loads a new batch of data from the source file and merges it into the existing <see cref="DataTable"/>.
  /// </summary>
  /// <param name="loadAllRemaining">
  /// If true, the progress dialog is shown in the background (SendToBack) to allow continued UI interaction;
  /// if false, the progress dialog is shown modally over the parent form.
  /// </param>
  /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
  /// <remarks>
  /// This method performs the following actions:
  /// <list type="bullet">
  ///   <item>Clears the current search highlights to prevent index mismatches during data merging.</item>
  ///   <item>Clears the current search highlights to prevent index mismatches during data merging.</item>
  ///   <item>Uses <see cref="m_ControlCancellation"/> to ensure the load operation is aborted if the control is disposed.</item>
  ///   <item>Invokes the <see cref="SteppedDataTableLoader"/> to fetch the next segment of data within a specific time limit.</item>
  ///   <item>Merges newly fetched rows into the main <see cref="DataTable"/> and refreshes the display filters.</item>
  /// </list>
  /// </remarks>
  private async Task LoadNextBatch(bool loadAllRemaining)
  {
    if (IsDisposed || m_FilterDataTable is null || m_IsLoadingBatch)
      return;
    var frm = FindForm();
    try
    {
      if (loadAllRemaining)
      {
        using var frmProgress = new FormProgress("Reading all remaining data... Please wait.", m_ControlCancellation.Token);
        frmProgress.Show(frm);
        mainDataGridView.Focus();
        await ProcessLoad(frmProgress, TimeSpan.MaxValue);
      }
      else
      {
        await this.RunWithHourglassAsync(async () => await ProcessLoad(new ProgressCancellation(m_ControlCancellation.Token), TimeSpan.FromSeconds(1)));
      }
    }
    catch (Exception ex) { Extensions.ShowError(ex, "Failed to load additional data rows."); }

    async Task ProcessLoad(IProgressWithCancellation progress, TimeSpan duration)
    {
      m_IsLoadingBatch = true;
      try
      {
        // 1. Stop any active auto-navigation jumps
        StopNavigation();

        // 2. Cancel the current search highlights
        OnSearchClear(this, EventArgs.Empty);

        using var newData = await m_SteppedDataTableLoader.GetNextBatch(duration, progress);
        if (newData.Rows.Count > 0)
        {
          SuspendLayout();
          try
          {
            m_FilterDataTable.OriginalTable.BeginLoadData();
            try { m_FilterDataTable.OriginalTable.Merge(newData, preserveChanges: false, MissingSchemaAction.Error); }
            finally { m_FilterDataTable.OriginalTable.EndLoadData(); }
            await RefreshDisplayAndFilterAsync(GetCurrentRowFilterType(), progress.CancellationToken);
          }
          finally
          {
            ResumeLayout();
          }
          System.Media.SystemSounds.Beep.Play();
        }
      }
      catch (OperationCanceledException)
      {
        // ignore
      }
      finally { m_IsLoadingBatch = false; }
    }
  }

  private void MoveFirst_Click(object sender, EventArgs e) => JumpToRow(0);

  private void MoveLast_Click(object sender, EventArgs e) => JumpToRow(mainDataGridView.RowCount - 1);

  private void NavButton_MouseDown(object sender, MouseEventArgs e)
  {
    if (e.Button != MouseButtons.Left) return;

    m_ActiveNavButton = sender as ToolStripButton;
    if (m_ActiveNavButton?.Enabled != true) return;

    // 1. Instant response: Always move exactly 1 row on the first click
    m_JumpDistance = 1;
    PerformNavigation(m_ActiveNavButton, m_JumpDistance);

    // 2. Setup the "Hold" behavior
    navRepeatTimer.Interval = initialDelay;
    navRepeatTimer.Start();
  }

  private void NavButton_MouseLeave(object sender, EventArgs e) =>
    // Safety: stop if the user slides the mouse off the button
    StopNavigation();

  private void NavButton_MouseUp(object sender, MouseEventArgs e) =>
    StopNavigation();

  private void NavRepeatTimer_Tick(object sender, EventArgs e)
  {
    if (m_ActiveNavButton?.Enabled != true)
    {
      StopNavigation();
      return;
    }

    // Set repeat interval to a steady, readable speed
    if (navRepeatTimer.Interval != repeatInterval)
      navRepeatTimer.Interval = repeatInterval;

    // 3. Perform the jump
    PerformNavigation(m_ActiveNavButton, m_JumpDistance);

    if (m_JumpDistance == 1)
      m_JumpDistance = 2;
    else if (m_JumpDistance < maxJumpDistance)
      m_JumpDistance = (int) (m_JumpDistance * 1.5);
  }

  private async void OnDataGridViewScroll(object? sender, ScrollEventArgs e)
  {
    // Only trigger if we aren't already loading and there is more data
    if (m_SteppedDataTableLoader.EndOfFile || m_IsLoadingBatch)
      return;

    // Trigger when the user scrolls to 90% of the current bar
    if (e.NewValue > (mainDataGridView.DataTable.Rows.Count * 0.9))
      await LoadNextBatch(loadAllRemaining: false);
  }

  /// <summary>
  /// Clears the search and cancels any running search operation.
  /// </summary>
  private void OnSearchClear(object? sender, EventArgs e)
  {
    searchControl.Hide();
    mainDataGridView.HighlightText = string.Empty;
    mainDataGridView.SafeBeginInvoke(mainDataGridView.Invalidate);
  }

  private async void OnSearchNext(object? sender, EventArgs e)
  {
    if (m_IsSearching)
      return;
    await FindNextAsync(forward: true);
  }

  private async void OnSearchPrev(object? sender, EventArgs e)
  {
    if (m_IsSearching)
      return;
    await FindNextAsync(forward: false);
  }

  private void PerformNavigation(ToolStripButton button, int stepSize)
  {
    int currentIndex = mainDataGridView.CurrentRow?.Index ?? 0;
    int targetIndex = currentIndex;

    // Only handle Next/Previous for the acceleration timer
    if (button == btnMoveNext)
      targetIndex = Math.Min(mainDataGridView.RowCount - 1, currentIndex + stepSize);
    else if (button == btnMovePrevious)
      targetIndex = Math.Max(0, currentIndex - stepSize);

    JumpToRow(targetIndex);

    // Stop the timer if we hit the top or bottom of the list
    if (targetIndex <= 0 || targetIndex >= mainDataGridView.RowCount - 1)
      StopNavigation();
  }

  private void ProcessManualNavigation()
  {
    if (int.TryParse(toolStripTextBoxPosition.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var targetRecord))
    {
      // Convert 1-based user input to 0-based index
      int targetIndex = targetRecord - 1;

      // Clamp values to valid row range
      if (targetIndex < 0) targetIndex = 0;
      if (targetIndex >= mainDataGridView.RowCount)
        targetIndex = mainDataGridView.RowCount - 1;

      if (mainDataGridView.RowCount > 0)
      {
        JumpToRow(targetIndex);
      }
    }
    else
    {
      // Revert to actual position if input is invalid
      RefreshToolStrip();
    }
  }

  /// <summary>
  /// Makes sure the data is displayed according to the filter type, e.g. show only errors or warnings
  /// </summary>
  /// <param name="filterType">The type of filter we want to see</param>
  /// <param name="cancellationToken">
  /// A token that can be used to cancel the read operation.
  /// Implementations should observe this token and stop reading promptly when cancellation is requested.
  /// </param>
  private async Task RefreshDisplayAndFilterAsync(RowFilterTypeEnum filterType, CancellationToken cancellationToken)
  {
    if (IsDisposed || m_FilterDataTable is null)
      return;

    using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    // Link the caller's cancellation token with our timeout token
    using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
    try
    {
      await this.RunWithHourglassAsync(async () =>
      {
        // 1. Run the background filter with the combined timeout token
        var (newDt, warnings, errors, warningOrErrors) = await m_FilterDataTable.FilterAsync(int.MaxValue, filterType, combinedCts.Token);
        combinedCts.Token.ThrowIfCancellationRequested();

        // 1. Store State
        var oldColIndex = mainDataGridView.CurrentCell?.ColumnIndex ?? 0;
        var oldRowIndex = mainDataGridView.CurrentCell?.RowIndex ?? 0;
        var oldSortedColumn = mainDataGridView.SortedColumn?.DataPropertyName;
        var oldOrder = mainDataGridView.SortOrder;

        // 2. Sync UI Filter Dropdown
        UpdateFilterTypeItems(filterType, warnings, errors, warningOrErrors, newDt.Rows.Count);

        combinedCts.Token.ThrowIfCancellationRequested();
        mainDataGridView.SuspendLayout();
        try
        {
          // 3. Apply New Data
          mainDataGridView.DataTable = newDt;
        }
        finally
        {
          mainDataGridView.ResumeLayout();
        }
        // 3b. Clear all visual glyphs from headers
        foreach (DataGridViewColumn col in mainDataGridView.Columns)
          col.HeaderCell.SortGlyphDirection = SortOrder.None;

        // 4. Update Column Visibility (Precise logic based on GetColumns)
#pragma warning disable IDE0301 // Simplify collection initialization
        var mColumnsInView = m_FilterDataTable?.GetColumns(filterType) ?? Array.Empty<string>();
#pragma warning restore IDE0301 // Simplify collection initialization

        // If we filter out all columns do not change visibility to avoid a blank grid
        if (mColumnsInView.Count + m_UniqueFieldName.Count>0)
        {
          foreach (DataGridViewColumn dgCol in mainDataGridView.Columns)
          {
            dgCol.Visible = m_UniqueFieldName.Contains(dgCol.DataPropertyName, StringComparer.OrdinalIgnoreCase)
                          || mColumnsInView.Contains(dgCol.DataPropertyName, StringComparer.OrdinalIgnoreCase);
          }
        }

        // 5. Restore Sorting
        if (oldOrder != SortOrder.None && !string.IsNullOrEmpty(oldSortedColumn))
          Sort(oldSortedColumn!, oldOrder == SortOrder.Ascending ? ListSortDirection.Ascending : ListSortDirection.Descending);

        combinedCts.Token.ThrowIfCancellationRequested();

        // 6. Restore Position
        try
        {
          // Ensure we have rows and a valid column index
          if (mainDataGridView.RowCount > 0 && mainDataGridView.ColumnCount > 0)
          {
            // Clamp the row index to the new total (in case the new filter has fewer rows)
            int targetRow = Math.Min(oldRowIndex, mainDataGridView.RowCount - 1);
            if (targetRow < 0) targetRow = 0;

            // Clamp the column index
            int targetCol = (oldColIndex >= 0 && oldColIndex < mainDataGridView.ColumnCount)
                ? oldColIndex
                : 0;

            // Ensure the column we are jumping to is actually visible
            if (!mainDataGridView.Columns[targetCol].Visible)
            {
              // Fallback to the first visible column
              var firstVisible = mainDataGridView.Columns.GetFirstColumn(DataGridViewElementStates.Visible);
              targetCol = firstVisible?.Index ?? targetCol;
            }

            // Set current cell and ensure it's visible to the user
            SetCurrentCell(mainDataGridView[targetCol, targetRow]);
          }
        }
        catch (Exception ex)
        {
          // Refocusing is "nice to have," don't let a failure here crash the load
          Logger.Debug("Could not restore cell focus: " + ex.Message);
        }
      });
      RefreshToolStrip();
    }
    catch (OperationCanceledException)
    {
      if (timeoutCts.IsCancellationRequested)
        Logger.Debug("RefreshDisplayAndFilterAsync timed out after 5 seconds.");
      else
        Logger.Debug("RefreshDisplayAndFilterAsync was canceled by the caller.");
      // ignore, we just want to stop the refresh if it takes too long or is canceled
    }
    m_UpdateVisibility = true;
  }

  /// <summary>
  /// Selects the specified cell and ensures it is scrolled into prominent view.
  /// </summary>
  private void SetCurrentCell(DataGridViewCell cell)
  {
    mainDataGridView.SelectionChanged -= UpdateNavigationUi;
    mainDataGridView.CurrentCell = cell;

    // --- Vertical Scrolling (Center the row) ---
    int visibleRows = mainDataGridView.DisplayedRowCount(includePartialRow: false);
    int firstRow = mainDataGridView.FirstDisplayedScrollingRowIndex;

    // Use a small buffer (e.g., 2 rows) so it doesn't wait until the very last pixel to scroll
    if (cell.RowIndex <= firstRow || cell.RowIndex >= (firstRow + visibleRows - 1))
      mainDataGridView.FirstDisplayedScrollingRowIndex = Math.Max(0, cell.RowIndex - (visibleRows / 2));

    // --- Horizontal Scrolling (The "Far Right" Fix) ---
    // Get the display rectangle of the cell relative to the grid's client area
    Rectangle cellRect = mainDataGridView.GetCellDisplayRectangle(cell.ColumnIndex, cell.RowIndex, cutOverflow: false);
    Rectangle gridRect = mainDataGridView.ClientRectangle;

    // Check if the cell's right edge is outside the grid's right edge
    var isPartiallyHiddenRight = cellRect.Right > gridRect.Right;
    var isPartiallyHiddenLeft = cellRect.Left < mainDataGridView.RowHeadersWidth;

    if (isPartiallyHiddenRight || isPartiallyHiddenLeft || !(cell.OwningColumn?.Displayed ?? false))
    {
      try
      {
        // Set this column as the first visible one to ensure it's fully on screen
        mainDataGridView.FirstDisplayedScrollingColumnIndex = cell.ColumnIndex;
      }
      catch
      {
        // Fallback for frozen columns or index errors
      }
    }
    RefreshToolStrip();
    mainDataGridView.SelectionChanged += UpdateNavigationUi;
  }

  private void StopNavigation()
  {
    navRepeatTimer.Stop();
    m_ActiveNavButton = null;
  }

  private void TimerLoadRemain_Tick(object? sender, EventArgs e)
  {
    timerLoadRemain.Enabled=false;
    _ = LoadNextBatch(loadAllRemaining: true);
  }

  private void TimerVisibility_Tick(object? sender, EventArgs e)
  {
    if (LicenseManager.UsageMode == LicenseUsageMode.Designtime)
    {
      timerVisibility.Enabled = false;
      return;
    }

    if (!m_UpdateVisibility)
      return;
    m_UpdateVisibility = false;
    // Focus the grid to clear ToolStrip highlighting
    if (ActiveControl == toolStripContainer)
      mainDataGridView.Focus();
    // do not do this again
    timerVisibility.Enabled = false;
    try
    {
      var source = (m_MenuDown) ? toolStripTop : toolStripNavigation;
      var target = (m_MenuDown) ? toolStripNavigation : toolStripTop;
      target.SuspendLayout();
      source.SuspendLayout();
      target.Font = Font;
      foreach (var item in m_ToolStripItemsToMove)
      {
        item.DisplayStyle = (m_MenuDown)
          ? ToolStripItemDisplayStyle.Image
          : ToolStripItemDisplayStyle.ImageAndText;
        if (source.Items.Contains(item))
          source.Items.Remove(item);
        if (target.Items.Contains(item))
          target.Items.Remove(item);
      }

      var hasData = EndOfFile && (mainDataGridView.DataTable.Rows.Count > 0);
      foreach (var item in m_ToolStripItemsToMove)
      {
        item.DisplayStyle = m_MenuDown ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText;
        target.Items.Add(item);
      }
      source.ResumeLayout(performLayout: true);
      target.ResumeLayout(performLayout: true);
      toolStripContainer.TopToolStripPanelVisible = !m_MenuDown;

      // Need to set the control containing the buttons to visible Regular
      toolStripButtonColumnLength.Visible = m_ShowButtons;
      toolStripButtonDuplicates.Visible = m_ShowButtons;
      toolStripButtonUniqueValues.Visible = m_ShowButtons;
      toolStripButtonStore.Visible = m_ShowButtons && (WriteFileAsync != null);
      toolStripButtonSource.Visible = m_ShowButtons && (DisplaySourceAsync != null);
      toolStripButtonHierarchy.Visible = m_ShowButtons;
      toolStripButtonStore.Enabled = hasData;
      btnMoveLast.Enabled = hasData;
      mainDataGridView.DataLoaded = hasData;
      toolStripTop.Visible = m_ShowButtons;
    }
    catch (InvalidOperationException ex)
    {
      Debug.WriteLine($"Issue updating UI: {ex.Message}");
    }
    finally
    {
      // now you could run this again
      timerVisibility.Enabled = true;
      RefreshToolStrip();
    }
  }

  /// <summary>
  /// Asynchronously exports the current filtered and sorted view of the data to a CSV file.
  /// </summary>
  private async void ToolStripButtonStoreAsCsvAsync(object? sender, EventArgs e)
  {
    if (WriteFileAsync == null)
      return;

    await toolStripButtonStore.RunWithHourglassAsync(async () =>
    {
      // Extract the column names first
      var columnsToExport = mainDataGridView.Columns.Cast<DataGridViewColumn>()
          .Where(col => col.Visible && col.DataPropertyName.NoArtificialField())
          .OrderBy(col => col.DisplayIndex)
          .Select(col => col.DataPropertyName);
      // Create the snapshot of the filtered/sorted data
      using var exportTable = mainDataGridView.DataTable.DefaultView.ToTable(distinct: false, [.. columnsToExport]);
#if NETSTANDARD2_1_OR_GREATER || NET5_0_OR_GREATER
      var wrapper = new DataTableWrapper(exportTable);
      await using (wrapper.ConfigureAwait(false))
#else
      using var wrapper = new DataTableWrapper(exportTable);
#endif
      // Use the wrapper to satisfy the ICsvReader requirement
      await WriteFileAsync.Invoke(m_ControlCancellation.Token, wrapper);
    }, ParentForm!);
  }

  /// <summary>
  /// Triggers a display refresh when the filter type selection changes.
  /// </summary>
  private async void ToolStripComboBoxFilterType_SelectedIndexChanged(object? sender, EventArgs e)
    => await RefreshDisplayAndFilterAsync(GetCurrentRowFilterType(), m_ControlCancellation.Token);

  private void ToolStripTextBoxPos_KeyDown(object? sender, KeyEventArgs e)
  {
    if (e.KeyCode == Keys.Enter)
    {
      e.Handled = true;
      e.SuppressKeyPress = true; // Prevents Windows 'ding'
      navInputTimer.Stop();    // Cancel the delay timer since we are acting immediately
      ProcessManualNavigation();
    }
  }
  private void ToolStripTextBoxTotal_TextChanged(object sender, EventArgs e)
  {
    var text = toolStripTextBoxTotal.Text;
    // 2. Calculate and set widths based on the font and content
    // We use the "total" string as the baseline for the width to keep both boxes consistent
    using Graphics g = toolStripTextBoxTotal.Control.CreateGraphics();
    // If the count is very small (e.g., < 100), ensure a minimum visible width
    if (text.Length < 3)
      text = "0000";
    var size = TextRenderer.MeasureText(g, text, toolStripTextBoxTotal.Font).Width + 12;// 12px for internal margins and cursor space
    toolStripTextBoxTotal.Width = size;
    toolStripTextBoxPosition.Width = size;
  }

  private void UpdateFilterTypeItems(RowFilterTypeEnum filterType, int warnings, int errors, int warningOrErrors, int total)
  {
    toolStripComboBoxFilterType.BeginUpdate();
    try
    {
      toolStripComboBoxFilterType.Items.Clear();

      // 1. Always add "All" (The base state)
      toolStripComboBoxFilterType.Items.Add(FormatItem(RowFilterTypeEnum.All));

      // 2. Conditionally add issue-based filters
      // Logic: Add if the count > 0 OR if it is the currently active filter
      if (warnings > 0 || filterType == RowFilterTypeEnum.Warning)
        toolStripComboBoxFilterType.Items.Add(FormatItem(RowFilterTypeEnum.Warning));

      if (errors > 0 || filterType == RowFilterTypeEnum.Errors)
        toolStripComboBoxFilterType.Items.Add(FormatItem(RowFilterTypeEnum.Errors));

      if ((warningOrErrors > 0 && warningOrErrors != warnings && warningOrErrors != errors) ||
          filterType == RowFilterTypeEnum.ErrorsAndWarning)
      {
        toolStripComboBoxFilterType.Items.Add(FormatItem(RowFilterTypeEnum.ErrorsAndWarning));
      }

      // 3. Add "Clean Records" only if there are clean and NOT clean
      // This keeps the UI tidy for perfectly clean files
      if ((total >warningOrErrors && warningOrErrors != 0) || filterType == RowFilterTypeEnum.Clean)
        toolStripComboBoxFilterType.Items.Add(FormatItem(RowFilterTypeEnum.Clean));

      // 4. Update UI State
      // Only enable/show if there's actually a choice to be made
      bool hasOptions = toolStripComboBoxFilterType.Items.Count > 1;
      toolStripComboBoxFilterType.Enabled = EndOfFile && hasOptions;
      toolStripComboBoxFilterType.Visible = m_ShowFilter && hasOptions;

      // 5. Synchronize Selection
      toolStripComboBoxFilterType.SelectedIndexChanged -= ToolStripComboBoxFilterType_SelectedIndexChanged;
      toolStripComboBoxFilterType.SelectedItem = FormatItem(filterType);
      toolStripComboBoxFilterType.SelectedIndexChanged += ToolStripComboBoxFilterType_SelectedIndexChanged;
    }
    finally
    {
      toolStripComboBoxFilterType.EndUpdate();
    }

    // Local Helper: Closures make this very efficient as it captures warnings/errors/total
    string FormatItem(RowFilterTypeEnum type)
    {
      if (type == RowFilterTypeEnum.All)
        return type.ShortDescription();

      int count = type switch
      {
        RowFilterTypeEnum.Clean => total - warningOrErrors,
        RowFilterTypeEnum.Warning => warnings,
        RowFilterTypeEnum.Errors => errors,
        RowFilterTypeEnum.ErrorsAndWarning => warningOrErrors,
        _ => total,
      };

      return $"{type.ShortDescription()} - {count:N0}";
    }
  }

  private void RefreshToolStrip()
  {
    try
    {
      this.SafeBeginInvoke(() =>
      {
        int current = (mainDataGridView.CurrentRow?.Index ?? 0) + 1;
        int total = mainDataGridView.RowCount;

        toolStripTextBoxPosition.Text = current.ToString(CultureInfo.InvariantCulture);
        toolStripTextBoxTotal.Text = total.ToString(CultureInfo.InvariantCulture);
        toolStripTextBoxTotal.ForeColor = EndOfFile ? SystemColors.WindowText : SystemColors.Highlight;
        toolStripTextBoxTotal.ToolTipText = EndOfFile ? "Total number of records" : "Number of records loaded so far";

        btnMoveFirst.Enabled = current > 1;
        btnMovePrevious.Enabled = current > 1;
        btnMoveNext.Enabled = current < total;
        btnMoveLast.Enabled = current < total;
      });
    }
    catch
    {
      //ignore
    }
  }

  /// <summary>
  /// Manually updates the position label and button states based on the Grid's current state.
  /// </summary>
  private void UpdateNavigationUi(object? sender, EventArgs eventArgs) => RefreshToolStrip();

}
