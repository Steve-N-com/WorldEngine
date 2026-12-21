import { InputHTMLAttributes, MouseEvent, ReactNode, useEffect, useMemo, useState } from "react";
import { bindTrigger, bindTriggerWithArgs, bindValue, useValue } from "cs2/api";
import { getModule } from "cs2/modding";
import { Scrollable, Tooltip } from "cs2/ui";
import styles from "./worldengine-panel.module.css";
import { PlaceSearch } from "./place-search";

// The panel draws what Core's PanelModel decided (PanelView.ToJson in the Mod's "panel" binding):
// the state's parts in order, then the version and the credits. It holds only what is being typed
// and whether it and the credits are open.
const group = "worldEngine";
const panel$ = bindValue<string>(group, "panel", "");
const setLatitude = bindTriggerWithArgs<[string]>(group, "setLatitude");
const setLongitude = bindTriggerWithArgs<[string]>(group, "setLongitude");
// Payload: "latitude|longitude|name" of a picked search result; the result list then closes.
const setPlace = bindTriggerWithArgs<[string]>(group, "setPlace");
const clearPlaceSearch = bindTrigger(group, "clearPlaceSearch");
const scaleDown = bindTrigger(group, "scaleDown");
const scaleUp = bindTrigger(group, "scaleUp");
const applySuggestion = bindTrigger(group, "useSuggestion");
const startImport = bindTrigger(group, "import");
const newMap = bindTrigger(group, "newMap");
// Cancel only asks; Stop cancels at the next safe point, Keep generating closes the question.
const askCancel = bindTrigger(group, "askCancel");
const confirmCancel = bindTrigger(group, "confirmCancel");
const keepImporting = bindTrigger(group, "keepImporting");
const openReportFolder = bindTrigger(group, "openReportFolder");
const toggleKnownLimits = bindTrigger(group, "toggleKnownLimits");
// Report a problem lists the zip's files; Create report writes it and opens its folder and the issue.
const reportProblem = bindTrigger(group, "reportProblem");
const createProblemReport = bindTrigger(group, "createProblemReport");
const cancelProblemReport = bindTrigger(group, "cancelProblemReport");
const toggleAdvanced = bindTrigger(group, "toggleAdvanced");
const toggleAdvancedGroup = bindTriggerWithArgs<[string]>(group, "toggleAdvancedGroup");
const back = bindTrigger(group, "back");
const setLayer = bindTriggerWithArgs<[string]>(group, "setLayer");
const setDetailLevel = bindTriggerWithArgs<[string]>(group, "setDetailLevel");
const toggleForceInvalidShape = bindTrigger(group, "toggleForceInvalidShape");
const toggleRecheckBuiltRoads = bindTrigger(group, "toggleRecheckBuiltRoads");
const toggleDiagnosticTables = bindTrigger(group, "toggleDiagnosticTables");
const toggleLeftHandTraffic = bindTrigger(group, "toggleLeftHandTraffic");
const toggleParkingLots = bindTrigger(group, "toggleParkingLots");
const toggleMappedGroundPaint = bindTrigger(group, "toggleMappedGroundPaint");
const toggleRealSeaFloor = bindTrigger(group, "toggleRealSeaFloor");
const toggleRoadBuilder = bindTrigger(group, "toggleRoadBuilder");
const setTreeDensity = bindTriggerWithArgs<[string]>(group, "setTreeDensity");
const setSmoothing = bindTriggerWithArgs<[string]>(group, "setSmoothing");
const toggleRoadClass = bindTriggerWithArgs<[string]>(group, "toggleRoadClass");
// Payload: what is typed in the Go to box (a street, a landmark or "latitude, longitude"); Core resolves it.
const goTo = bindTriggerWithArgs<[string]>(group, "goTo");

interface Control { id: string; label: string; enabled: boolean; checked: boolean; visible: boolean; tooltip: string; }
interface Group { toggle: Control; sections: string[]; }
interface LayerGroup { label: string; layers: Control[]; }
interface Target { name: string; latitude: string; longitude: string; }
interface Step { id: string; name: string; status: string; }
interface PanelView {
    busy: boolean;
    state: string; sections: string[]; advancedGroups: Group[]; advanced: Control;
    placeLine: string; placeVersion: number; detailDescription: string; versionLine: string;
    texts: Record<string, string>; tooltips: Record<string, string>;
    latitude: string; longitude: string;
    scaleLabel: string; scaleDown: Control; scaleUp: Control; widthLine: string;
    checkLine: string; suggestionLine: string; suggestionTooltip: string; useSuggestion: Control; scaleNote: string; estimateLine: string;
    layers: Control[]; layerGroups: LayerGroup[]; detailLevels: Control[];
    forceInvalidShape: Control; recheckBuiltRoads: Control; diagnosticTables: Control; leftHandTraffic: Control; parkingLots: Control; mappedGroundPaint: Control; realSeaFloor: Control; roadBuilder: Control; roadBuilderNote: string;
    treeDensities: Control[]; smoothings: Control[]; roadClasses: Control[];
    import: Control; cancel: Control; cancelQuestion: string; confirmCancel: Control; keepImporting: Control;
    back: Control; importBlock: string; progress: string; clock: string;
    stepLine: string; barPercent: number; elapsedLine: string; timeLeftLine: string; steps: Step[]; problems: string[]; miniBar: Control;
    go: Control; goToHelp: string; goToTargets: Target[]; goToStatus: string;
    heading: string; summary: string[]; roadsNeedingAnarchyLine: string; roadsNeedingAnarchyTooltip: string;
    nextSteps: string[]; reportPathLine: string; openReportFolder: Control;
    knownLimitsFold: Control; knownLimitLines: string[]; credits: string[];
    reportProblem: Control; problemReportContents: string[]; createProblemReport: Control; cancelProblemReport: Control; problemReportLine: string;
}

// The game's own tooltip (cs2/ui Tooltip) on one element; none when the panel model gave no text.
const tip = (text: string | undefined, element: JSX.Element) => text ? <Tooltip key={element.key ?? undefined} tooltip={text}>{element}</Tooltip> : element;

// A disabled button is drawn dimmed by a class: the game's interface does not know the :disabled selector.
const dim = (name: string, enabled: boolean) => enabled ? name : `${name} ${styles.off}`.trim();

// One of the game's own glyphs (Media/Glyphs), drawn in one colour through a mask.
const Glyph = ({ name, className }: { name: string; className?: string }) => {
    const image = `url(Media/Glyphs/${name}.svg)`;
    return <div className={className ? `${styles.glyph} ${className}` : styles.glyph} style={{ maskImage: image, WebkitMaskImage: image }} />;
};

// The tones of the three counts of a Layer's line, in their order: built, rough, missing.
const countTones = [styles.good, styles.rough, styles.missing];

// The right side of a summary row. "2463 built, 290 rough, 72 missing" is drawn as three counts, each in its
// tone (a zero is dimmed); any other text is drawn as it is.
const rowValue = (text: string) => {
    const counts = text.split(", ").map(piece => /^(\d+) (.+)$/.exec(piece));
    if (counts.length !== countTones.length || counts.some(c => !c)) return <div className={styles.rowValue}>{text}</div>;
    return (
        <div className={styles.counts}>
            {counts.map((c, index) => (
                <div key={index} className={styles.count}>
                    <div className={c![1] === "0" ? styles.zero : countTones[index]}>{c![1]}</div>
                    <div className={styles.countName}>{c![2]}</div>
                </div>
            ))}
        </div>
    );
};

// A line "Name: text" is drawn as a row with the name on the left; any other line fills the row.
const row = (line: string) => {
    const colon = line.indexOf(": ");
    return colon > 0 && colon <= 24
        ? <div key={line} className={styles.row}><div className={styles.rowName}>{line.slice(0, colon)}</div>{rowValue(line.slice(colon + 2))}</div>
        : <div key={line} className={styles.row}><div className={styles.rowValue}>{line}</div></div>;
};

// The place line "Place: name (latitude, longitude)" is drawn as the name, with the coordinates on their own
// dimmed line under it, so a long name wraps cleanly. Each is one piece of text: the game's interface does not
// flow several pieces along one line.
const place = (line: string) => {
    const parts = /^[^:]*: (.*?)(?: \(([-\d., ]+)\))?$/.exec(line);
    return !parts
        ? <p className={styles.placeName}>{line}</p>
        : <div><p className={styles.placeName}>{parts[1]}</p>{parts[2] && <p className={styles.note}>{parts[2]}</p>}</div>;
};

// Give a text field keyboard focus on the first press.
const focusOnPress = (e: MouseEvent<HTMLInputElement>) => {
    if (document.activeElement !== e.currentTarget) e.currentTarget.focus();
};

// The game's own text field (registered by the game's UI as game-ui/common/input/text/text-input.tsx). While it has
// focus it holds the game's key bindings back, so Backspace and Ctrl+A edit the text instead of reaching the editor;
// a plain input took letters but lost those keys after an Import (#128). A plain input if the game ever moves it.
let gameTextInput: any = undefined;
const GameTextInput = (props: InputHTMLAttributes<HTMLInputElement>) => {
    if (gameTextInput === undefined) {
        try { gameTextInput = getModule("game-ui/common/input/text/text-input.tsx", "TextInput") ?? null; }
        catch { gameTextInput = null; }
    }
    const Field = gameTextInput;
    return Field ? <Field {...props} selectAllOnFocus={false} /> : <input {...props} />;
};

export const WorldEnginePanel = ({ menu = false }: { menu?: boolean }) => {
    const [open, setOpen] = useState(false);
    const [showCredits, setShowCredits] = useState(false);
    const json = useValue(panel$);
    const view = useMemo(() => (json ? JSON.parse(json) as PanelView : null), [json]);
    // A menu Import continues in the editor. Open its progress panel once when it starts.
    useEffect(() => { if (!menu && view?.busy) setOpen(true); }, [menu, view?.busy]);
    // What is typed in the Latitude and Longitude fields; until then the Mod's place.
    const [typedLatitude, setTypedLatitude] = useState<string | null>(null);
    const [typedLongitude, setTypedLongitude] = useState<string | null>(null);
    const typeLatitude = (text: string) => { setTypedLatitude(text); setLatitude(text); };
    const typeLongitude = (text: string) => { setTypedLongitude(text); setLongitude(text); };
    // The place was set elsewhere (a pick, a new map): the fields show it again instead of what was typed.
    const placeVersion = view?.placeVersion;
    useEffect(() => { setTypedLatitude(null); setTypedLongitude(null); }, [placeVersion]);
    const pick = (latitude: string, longitude: string, name: string) => { setPlace(`${latitude}|${longitude}|${name}`); clearPlaceSearch(); };
    const [goText, setGoText] = useState("");
    const go = () => goTo(goText);

    if (!view) return <div className={styles.anchor}><button className={styles.toggle} onClick={() => setOpen(!open)}>World Engine</button></div>;
    const t = view.texts;
    const tips = view.tooltips;

    // A choice of one: a row of chips, the chosen one lit.
    const chips = (controls: Control[], label: string, choose: (id: string) => void) => (
        <div className={styles.chips} role="radiogroup" aria-label={label}>
            {controls.map(c => tip(c.tooltip,
                <button key={c.id} role="radio" aria-checked={c.checked} disabled={!c.enabled}
                    className={dim(c.checked ? styles.chipOn : styles.chip, c.enabled)} onClick={() => choose(c.id)}>{c.label}</button>
            ))}
        </div>
    );
    // A choice of one inside a group: its name on the left, the chips on the right.
    const choiceRow = (controls: Control[], label: string, choose: (id: string) => void) => (
        <div className={styles.field}>
            <div className={styles.label}>{label}</div>
            <div className={styles.fieldControl}>{chips(controls, label, choose)}</div>
        </div>
    );
    // A plain button of the panel, dimmed when it cannot be pressed.
    const button = (c: Control, press: () => void, look: string = styles.button) => tip(c.tooltip,
        <button key={c.id} className={dim(look, c.enabled)} disabled={!c.enabled} onClick={press}>{c.label}</button>
    );
    // A switch: its name on the left, the switch on the right, with its tooltip (the model's label starts with "[x] " or "[ ] ").
    const toggle = (c: Control, flip: () => void, describedBy?: string) => tip(c.tooltip,
        <button key={c.id} role="checkbox" aria-checked={c.checked} disabled={!c.enabled} aria-describedby={describedBy}
            className={dim(styles.switchRow, c.enabled)} onClick={flip}>
            <div className={styles.switchName}>{c.label.replace(/^\[[ x]\] /, "")}</div>
            <div className={c.checked ? `${styles.switch} ${styles.switchOn}` : styles.switch}><div className={styles.knob} /></div>
        </button>
    );
    // A fold's head: an arrow that points down when open, then the name (the model's label starts with "+ " or "- ").
    const fold = (c: Control, flip: () => void, look: string) => (
        <button className={look} aria-expanded={c.checked} onClick={flip}>
            <Glyph name={c.checked ? "ThickStrokeArrowDown" : "ThickStrokeArrowRight"} className={styles.arrow} />
            <div>{c.label.replace(/^[+-] /, "")}</div>
        </button>
    );
    // A card: an outlined block with a small heading (and, on its right, what the heading names).
    const card = (id: string, heading: ReactNode, body: ReactNode, aside?: ReactNode) => (
        <div key={id} className={styles.card}>
            <div className={styles.cardHead}><div className={styles.cardName}>{heading}</div>{aside}</div>
            <div className={styles.cardBody}>{body}</div>
        </div>
    );
    // The share of the steps done, drawn in the panel and in the small bar.
    const bar = <div className={styles.bar}><div className={styles.barFill} style={{ width: `${view.barPercent}%` }} /></div>;
    // Where the panel is: choosing the place (1), generating (2) or finished (3).
    const stage = view.busy ? 2 : view.sections.indexOf("generate") >= 0 ? 1 : 3;
    const stageTab = (number: number, name: string) => (
        <div className={number === stage ? `${styles.stage} ${styles.stageNow}` : styles.stage}>
            <div className={number < stage ? `${styles.stageMark} ${styles.stageDone}` : number === stage ? `${styles.stageMark} ${styles.stageMarkNow}` : styles.stageMark}>
                {number < stage ? <Glyph name="Checkmark" className={styles.stageCheck} /> : <div>{number}</div>}
            </div>
            <div>{name}</div>
        </div>
    );
    // Report a problem is drawn beside Open report folder when the report part is listed.
    const reportRow = view.sections.indexOf("report") >= 0;

    // One part of the panel, by the id the panel model lists it under.
    const part = (id: string): ReactNode => {
        switch (id) {
            case "search": return card(id, t.placeGroup, (
                <div>
                    {/* Keyed by the place version, so a new map or a pick starts the search box empty. */}
                    {tip(tips.search, <div><PlaceSearch key={view.placeVersion} placeholder={t.searchPlaceholder} searchLabel={t.search} onPick={pick} /></div>)}
                    {view.placeLine && <div className={styles.chosenPlace}>{place(view.placeLine)}</div>}
                </div>
            ));
            case "detailLevel": return card(id, t.detailLevel, (
                <div>
                    {chips(view.detailLevels, t.detailLevel, setDetailLevel)}
                    <p className={styles.note}>{view.detailDescription}</p>
                </div>
            ));
            case "scale": return card(id, tip(tips.scale, <div>{t.scale}</div>), (
                <div>
                    <p className={styles.plain}>{view.widthLine}</p>
                    {view.checkLine && <p className={styles.note}>{view.checkLine}</p>}
                    {/* The suggestion is advice: Use sets the Scale; the tooltip says why. */}
                    {view.useSuggestion.visible && tip(view.suggestionTooltip,
                        <div className={styles.advice}>
                            <div className={styles.adviceText}>{view.suggestionLine}</div>
                            <button className={dim(styles.chip, view.useSuggestion.enabled)} disabled={!view.useSuggestion.enabled} onClick={() => applySuggestion()}>{view.useSuggestion.label}</button>
                        </div>
                    )}
                </div>
            ), <div className={styles.cardValue}>{view.scaleLabel}</div>);
            // Generate is not a card: it is the bar fixed under the scrolling parts (see below).
            case "generate": return null;
            case "advanced": return (
                <div key={id} className={styles.card}>
                    {fold(view.advanced, () => toggleAdvanced(), view.advancedGroups.length > 0 ? `${styles.foldHead} ${styles.foldOpen}` : styles.foldHead)}
                    {view.advancedGroups.map(g => (
                        <div key={g.toggle.id} className={styles.group}>
                            {fold(g.toggle, () => toggleAdvancedGroup(g.toggle.id), styles.groupHead)}
                            {g.sections.length > 0 && <div className={styles.groupBody}>{g.sections.map(section => {
                                const drawn = part(section);
                                return drawn ? <div key={section} className={styles.part}>{drawn}</div> : null;
                            })}</div>}
                        </div>
                    ))}
                </div>
            );
            case "place": return (
                <div key={id}>
                    {tip(tips.place, <label className={styles.field}><div className={styles.label}>{t.latitude}</div><input value={typedLatitude ?? view.latitude} onChange={e => typeLatitude(e.target.value)} /></label>)}
                    {tip(tips.place, <label className={styles.field}><div className={styles.label}>{t.longitude}</div><input value={typedLongitude ?? view.longitude} onChange={e => typeLongitude(e.target.value)} /></label>)}
                </div>
            );
            case "scaleStepper": return (
                <div key={id}>
                    <div className={styles.field}>
                        <div className={styles.label}>{t.scale}</div>
                        <div className={styles.stepper}>
                            {tip(view.scaleDown.tooltip, <button className={dim(styles.stepButton, view.scaleDown.enabled)} disabled={!view.scaleDown.enabled} onClick={() => scaleDown()} aria-label={t.smallerScale}>{view.scaleDown.label}</button>)}
                            <div className={styles.stepperValue}>{view.scaleLabel}</div>
                            {tip(view.scaleUp.tooltip, <button className={dim(styles.stepButton, view.scaleUp.enabled)} disabled={!view.scaleUp.enabled} onClick={() => scaleUp()} aria-label={t.largerScale}>{view.scaleUp.label}</button>)}
                        </div>
                    </div>
                    <p className={styles.note}>{view.widthLine}</p>
                    {view.scaleNote && <p className={styles.warning}>{view.scaleNote}</p>}
                </div>
            );
            case "layers": return (
                <div key={id} role="group" aria-label={t.layers}>
                    {view.layerGroups.map(g => (
                        <div key={g.label} className={styles.layerGroup} role="group" aria-label={g.label}>
                            <div className={styles.layerHeading}>{g.label}</div>
                            <div className={styles.switches}>
                                {g.layers.map(layer => <div key={layer.id} className={styles.half}>{toggle(layer, () => setLayer(`${layer.id}|${!layer.checked}`))}</div>)}
                            </div>
                        </div>
                    ))}
                </div>
            );
            // Hidden when Road Builder is absent; the note says why it cannot be used, when it cannot.
            case "roadBuilder": return view.roadBuilder.visible && (
                <div key={id}>
                    {toggle(view.roadBuilder, () => toggleRoadBuilder(), view.roadBuilderNote ? "worldengine-road-builder-note" : undefined)}
                    {view.roadBuilderNote && <p id="worldengine-road-builder-note" className={styles.note}>{view.roadBuilderNote}</p>}
                </div>
            );
            case "mappedGroundPaint": return <div key={id}>{toggle(view.mappedGroundPaint, () => toggleMappedGroundPaint())}</div>;
            case "realSeaFloor": return <div key={id}>{toggle(view.realSeaFloor, () => toggleRealSeaFloor())}</div>;
            case "leftHandTraffic": return <div key={id}>{toggle(view.leftHandTraffic, () => toggleLeftHandTraffic())}</div>;
            case "parkingLots": return <div key={id}>{toggle(view.parkingLots, () => toggleParkingLots())}</div>;
            case "developer": return (
                <div key={id}>
                    {toggle(view.forceInvalidShape, () => toggleForceInvalidShape())}
                    {toggle(view.recheckBuiltRoads, () => toggleRecheckBuiltRoads())}
                    {toggle(view.diagnosticTables, () => toggleDiagnosticTables())}
                </div>
            );
            case "treeDensity": return <div key={id}>{choiceRow(view.treeDensities, t.treeDensity, setTreeDensity)}</div>;
            // All, or any mix of the four classes: several chips can be on, so they get the full width under their name.
            case "roadClasses": return (<div key={id} className={styles.fieldStack}><div className={styles.label}>{t.roadClasses}</div>{chips(view.roadClasses, t.roadClasses, toggleRoadClass)}</div>);
            case "smoothing": return <div key={id}>{choiceRow(view.smoothings, t.smoothing, setSmoothing)}</div>;
            case "progress": {
                // "Step 5 of 18: Building roads": the count is a small line above the step's name.
                const colon = view.stepLine.indexOf(": ");
                return (
                    <div key={id} className={styles.card}>
                        <div className={styles.cardBody}>
                            {/* The heading shares its row with Back, when there is one. */}
                            {view.heading && (
                                <div className={styles.headRow}>
                                    <p className={styles.heading}>{view.heading}</p>
                                    {view.back.visible && button(view.back, () => back(), styles.chip)}
                                </div>
                            )}
                            {/* While generating: the step and its number, the bar, the time elapsed and left, then the detailed text and any failed Layer. */}
                            {view.stepLine && colon > 0 && <p className={styles.stepCount}>{view.stepLine.slice(0, colon)}</p>}
                            {view.stepLine && <p className={styles.step}>{colon > 0 ? view.stepLine.slice(colon + 2) : view.stepLine}</p>}
                            {view.stepLine && bar}
                            {(view.elapsedLine || view.timeLeftLine) && <div className={styles.times}><div>{view.elapsedLine}</div><div>{view.timeLeftLine}</div></div>}
                            {view.progress && <p className={view.stepLine ? styles.note : styles.plain}>{view.progress}</p>}
                            {view.problems.map(line => <p key={line} className={styles.warning}>{line}</p>)}
                            {view.cancel.visible && <div className={styles.actions}>{button(view.cancel, () => askCancel())}</div>}
                            {view.cancelQuestion && <p className={styles.question}>{view.cancelQuestion}</p>}
                            {(view.confirmCancel.visible || view.keepImporting.visible) && (
                                <div className={styles.actions}>
                                    {view.confirmCancel.visible && button(view.confirmCancel, () => confirmCancel())}
                                    {view.keepImporting.visible && button(view.keepImporting, () => keepImporting())}
                                </div>
                            )}
                        </div>
                    </div>
                );
            }
            // Back is drawn beside the heading; alone only when there is no heading.
            case "back": return view.back.visible && !view.heading && (
                <div key={id} className={styles.actions}>{button(view.back, () => back())}</div>
            );
            case "summary": return (view.summary.length > 0 || view.roadsNeedingAnarchyLine) && card(id, t.summaryGroup, (
                <div>
                    {view.summary.length > 0 && <div className={styles.table}>{view.summary.map(row)}</div>}
                    {/* The check of built roads, set apart from the table; the tooltip says why the game rejects edits to them. */}
                    {view.roadsNeedingAnarchyLine && tip(view.roadsNeedingAnarchyTooltip, <p className={styles.anarchy}>{view.roadsNeedingAnarchyLine}</p>)}
                </div>
            ));
            case "nextSteps": return view.nextSteps.length > 0 && card(id, t.nextSteps,
                <div>{view.nextSteps.map(line => <p key={line} className={styles.listLine}>{line}</p>)}</div>
            );
            case "report": return (view.reportPathLine || view.openReportFolder.visible || view.reportProblem.visible) && card(id, t.reportGroup, (
                <div>
                    {view.reportPathLine && <p className={`${styles.note} ${styles.path}`}>{view.reportPathLine}</p>}
                    {(view.openReportFolder.visible || view.reportProblem.visible) && (
                        <div className={styles.actions}>
                            {view.openReportFolder.visible && button(view.openReportFolder, () => openReportFolder())}
                            {/* Report a problem shares the row; what it lists and asks is drawn by the part below. */}
                            {view.reportProblem.visible && button(view.reportProblem, () => reportProblem())}
                        </div>
                    )}
                </div>
            ));
            case "problemReport": return ((view.reportProblem.visible && !reportRow) || view.problemReportContents.length > 0 || view.createProblemReport.visible || view.cancelProblemReport.visible || view.problemReportLine) && (
                <div key={id} className={styles.card}>
                    <div className={styles.cardBody}>
                        {view.reportProblem.visible && !reportRow && <div className={styles.actions}>{button(view.reportProblem, () => reportProblem())}</div>}
                        {view.problemReportContents.length > 0 && <div className={styles.table}>{view.problemReportContents.map(row)}</div>}
                        {(view.createProblemReport.visible || view.cancelProblemReport.visible) && (
                            <div className={styles.actions}>
                                {view.createProblemReport.visible && button(view.createProblemReport, () => createProblemReport(), styles.accentButton)}
                                {view.cancelProblemReport.visible && button(view.cancelProblemReport, () => cancelProblemReport())}
                            </div>
                        )}
                        {view.problemReportLine && <p className={`${styles.note} ${styles.path}`}>{view.problemReportLine}</p>}
                    </div>
                </div>
            );
            case "knownLimits": return view.knownLimitsFold.visible && (
                <div key={id} className={styles.card}>
                    {fold(view.knownLimitsFold, () => toggleKnownLimits(), view.knownLimitLines.length > 0 ? `${styles.foldHead} ${styles.foldOpen}` : styles.foldHead)}
                    {view.knownLimitLines.length > 0 && <div className={styles.cardBody}>{view.knownLimitLines.map(line => <p key={line} className={styles.note}>{line}</p>)}</div>}
                </div>
            );
            case "goTo": return card(id, tip(tips.goTo, <div>{t.goTo}</div>), (
                <div role="group" aria-label={t.goTo}>
                    <div className={styles.label}>{t.goToBox}</div>
                    {/* One controlled game text field without a placeholder. Not wrapped in a <label>: the row holds the
                        input and its buttons, and a label holding two controls made the game's UI engine move the first
                        click's focus away from the input (the Latitude and Longitude labels hold only their input). */}
                    <div className={styles.goToFields}>
                        <GameTextInput aria-label={t.goToBox} value={goText} onMouseDown={focusOnPress} onChange={e => setGoText(e.currentTarget.value)} onKeyDown={e => { if ((e.key === "Enter" || e.keyCode === 13) && view.go.enabled) go(); }} />
                        <button className={styles.clear} onClick={() => setGoText("")} aria-label={t.clearGoTo}><Glyph name="Close" /></button>
                        {button(view.go, go)}
                    </div>
                    <p className={styles.note}>{view.goToHelp}</p>
                    {view.goToTargets.length > 0 && (
                        <div className={styles.targets}>
                            {view.goToTargets.map(target => (
                                <button key={`${target.name}|${target.latitude}|${target.longitude}`} className={dim(styles.target, view.go.enabled)} disabled={!view.go.enabled} onClick={() => {
                                    const typed = `${target.latitude}, ${target.longitude}`;
                                    setGoText(typed); goTo(typed);
                                }}>{target.name}</button>
                            ))}
                        </div>
                    )}
                    {/* Always present with room reserved, so a status or error line appearing does not move anything. */}
                    <p className={styles.goToStatus}>{view.goToStatus}</p>
                </div>
            ));
            default: return null;
        }
    };

    return (
        <div className={menu ? styles.menuAnchor : styles.anchor}>
            <button className={open ? `${styles.toggle} ${styles.toggleOpen}` : styles.toggle} onClick={() => setOpen(!open)} aria-expanded={open}>{t.title}</button>
            {/* The small bar under the button while the panel is closed; pressing it opens the panel. */}
            {!open && view.miniBar.visible && (
                <button className={styles.miniBar} onClick={() => setOpen(true)}>
                    <div>{view.miniBar.label}</div>
                    {bar}
                    <div className={styles.note}>{view.elapsedLine}</div>
                </button>
            )}
            {open && (
                <section className={styles.panel} aria-label={t.title}>
                    <div className={styles.titleBar}>
                        <div className={styles.title}>{t.title}</div>
                        <button className={styles.close} onClick={() => setOpen(false)} aria-label={t.close}><Glyph name="Close" /></button>
                    </div>
                    {/* Where the panel is: the place, generating, finished. */}
                    <div className={styles.stages}>
                        {stageTab(1, t.stagePlace)}
                        {stageTab(2, t.stageGenerate)}
                        {stageTab(3, t.stageFinished)}
                    </div>
                    {/* The parts scroll inside a box bounded by the window height (vh); Generate stays fixed under them. */}
                    <Scrollable className={styles.body} vertical trackVisibility="scrollable">
                        <div className={styles.parts}>{view.sections.map(part)}</div>
                    </Scrollable>
                    {stage === 1 && (
                        <div className={styles.dock}>
                            {view.estimateLine && <p className={styles.dockLine}>{view.estimateLine}</p>}
                            {view.progress && <p className={styles.dockLine}>{view.progress}</p>}
                            {button(view.import, () => menu ? newMap() : startImport(), styles.primary)}
                            {view.importBlock && <p className={styles.warning}>{view.importBlock}</p>}
                            <p className={styles.note}>{menu ? "Generate opens a new map in the editor. You decide when to save it." : t.emptyMapLine}</p>
                        </div>
                    )}
                    <div className={styles.footer}>
                        <p className={styles.version}>{view.versionLine}</p>
                        <button className={styles.creditsToggle} onClick={() => setShowCredits(!showCredits)} aria-expanded={showCredits}>
                            {showCredits ? t.hideCredits : t.showCredits}
                        </button>
                        {showCredits && <Scrollable className={styles.credits} vertical trackVisibility="scrollable"><div>{view.credits.map(line => <p key={line} className={styles.note}>{line}</p>)}</div></Scrollable>}
                    </div>
                </section>
            )}
        </div>
    );
};
