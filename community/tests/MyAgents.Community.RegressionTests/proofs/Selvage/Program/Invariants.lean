import Selvage.Program.Outcomes

/-!
# Rules with exceptions and with loops (ADR-05)

`HoldsT` is what `Spec.Throws` says: where one of the conditions holds, the method ends in exactly this exception; where none
does, it returns and the postcondition holds. The conditions are read before the call. A condition without a value, and two
that hold together and name different exceptions, are a violation.

An `Invariant` is an aid of the proof and no part of the statement: whatever invariant, measure or offset it names, `looping` proves
the rule about the method as it is. The invariant and that the measure is not negative are shown where the run first comes to the
head; from there, a run from any state with the invariant ends, or comes to the head again with the invariant and a smaller measure,
or comes to the head of a later loop. The induction over the measure gives that the loop ends.
-/

namespace Selvage.Program
open Selvage

/-- An exception and the condition under which the rule asks for it. -/
abbrev Asked := List (Exn × Expr)

/-- The exception asked for, `some none` if the method has to return, `none` if the rule has no meaning for this input. -/
def outcome (env : List Val) : Asked → Option Exn → Option (Option Exn)
  | [], e => some e
  | (x, c) :: rest, e => match eval env none c with
    | .ok (.bool true) => if e = none ∨ e = some x then outcome env rest (some x) else none
    | .ok (.bool false) => outcome env rest e
    | _ => none

def EndsAs (c : Contract) (p : Program) (args : List Value) (w : World) (frame : Frame) : Option (Option Exn) → Prop
  | some none => ∃ v w', Ends p frame w (.returned v w') ∧
      Selvage.Holds (c.read p.image ⟨args, w.heap, w'.heap, v⟩) (resultVal c.returns v) c.ensures
  | some (some e) => ∃ w', Ends p frame w (.threw e w')
  | none => False

def HoldsT (c : Contract) (asked : Asked) (p : Program) : Prop :=
  ∀ (args : List Value) (w : World), w.Ok p.image → ArgsOk p.image w.heap c.params args →
    ((p.image.method p.image.entry).any (!·.isStatic) = true → args.head? ≠ some (.ref none)) →
    Selvage.Holds (c.read p.image ⟨args, w.heap, w.heap, none⟩) none c.requires →
    ∃ frame, enter p p.image.entry args = some frame ∧
      EndsAs c p args w frame (outcome (c.read p.image ⟨args, w.heap, w.heap, none⟩) asked none)

/-- The required type of a rule with `Spec.Throws`. -/
def Contract.Throwing (c : Contract) (asked : Asked) (body : Image) : Prop :=
  ∃ p, load body = some p ∧ p.valid = true ∧
    (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true ∧ HoldsT c asked p

/-- Without exceptions it is the rule as before. -/
theorem HoldsT.plain {c : Contract} {p : Program} (h : HoldsT c [] p) : Holds c p := by
  intro args w hw ha ht hr
  obtain ⟨frame, hf, v, w', ⟨_, fuel, he⟩, hens⟩ := h args w hw ha ht hr
  exact ⟨frame, fuel, v, w', hf, he, hens⟩

/-! ## The conditions -/

/-- `head`: offset of the instruction with which every round starts. `observe` counts the arguments of the call first, then the
    arguments as they are at the head, then the local variables. -/
structure Invariant where
  head : Nat
  observe : List Observation
  invariant : Expr
  measure : Expr

/-- A slot whose every value is a number of its type. -/
def Kind.isNumber : Kind → Bool
  | .bool | .int32 | .int64 | .num _ => true
  | _ => false

def Code.assigns (c : Code) (n : Nat) : Bool := c.instrs.any fun (_, i, _) => i == .starg n

/-- An argument that the code never assigns is the one passed; any other has to be a number. -/
def kept (c : Code) : Nat → List Kind → List SVal → List SVal → Bool
  | _, [], [], [] => true
  | n, k :: ks, a :: as, b :: bs => (if c.assigns n then k.isNumber else decide (a = b)) && kept c (n + 1) ks as bs
  | _, _, _, _ => false

def current (c : Code) : Nat → List SVal → List SVal → List SVal
  | n, a :: as, b :: bs => (if c.assigns n then b else a) :: current c (n + 1) as bs
  | _, _, _ => []

def outcomeVC (env : List (Ty × Option Term)) (k : Option Exn → SWorld → VC) : Asked → Option Exn → SWorld → VC
  | [], e, w => k e w
  | (x, c) :: rest, e, w => match translate env none c with
    | some (.bool, d, v) => need d (branch v w fun b w =>
        if b then (if e = none ∨ e = some x then outcomeVC env k rest (some x) w else .fail) else outcomeVC env k rest e w)
    | _ => .fail

/-- Up to where the method starts. -/
def opening (c : Contract) (asked : Asked) (p : Program) (m : Method) (kinds : List Kind) (args : List SVal) (known : Term)
    (k : Option Exn → SWorld → VC) : VC :=
  if !c.items.isEmpty then .fail else
  .assume known (.assume (thisTerm m.isStatic args) (
    observeAll kinds p args none c.observe ⟨[], [], [], learn [] (thisTerm m.isStatic args) true, [], none⟩ fun env w =>
      match translate env none c.requires with
      | some (.bool, d, v) => .assume (d.mkAnd v) (outcomeVC env k asked none { w with path := learn w.path (d.mkAnd v) true })
      | _ => .fail))

/-- What is left when the method returns. -/
def closing (c : Contract) (p : Program) (kinds : List Kind) (args : List SVal) (expect : Option Exn) (r : Option SVal) (w : SWorld) : VC :=
  if expect.isSome || !c.items.isEmpty then .fail else
  observeAll kinds p args r c.observe w fun env _ => match scalarResult c.returns r with
    | some result => match translate env result c.ensures with
      | some (.bool, d, v) => .done (d.mkAnd v)
      | _ => .fail
    | none => .fail

/-- An exception is an end only if the rule asks for it. -/
def raising (expect : Option Exn) (e : Exn) (_ : SWorld) : VC := if expect = some e then .done .tt else .fail

def loopAt (pc : Nat) : List Invariant → Nat → Option (Nat × Invariant)
  | [], _ => none
  | l :: ls, n => if l.head = pc then some (n, l) else loopAt pc ls (n + 1)

/-- Invariant and measure as terms: when both have a value, whether the invariant holds, the measure. -/
def annotation (l : Invariant) (env : List (Ty × Option Term)) : Option (Term × Term × Term) :=
  match translate env none l.invariant, translate env none l.measure with
  | some (.bool, d, v), some (ty, d', t) => if ty = .bool then none else some (d.mkAnd d', v, t)
  | _, _ => none

/-- What is left at the head of a loop. `last`: the loop the run started in, and the measure there. -/
def arriving (loops : List Invariant) (p : Program) (m : Method) (code : Code) (kinds : List Kind) (args : List SVal) (last : Option (Nat × Term))
    (f : SFrame) (w : SWorld) : VC :=
  match loopAt f.pc loops 0 with
  | none => .fail
  | some (n, l) =>
    if f.stack = [] ∧ f.method = m ∧ f.code = code ∧ w.news.length = 0 ∧ w.writes = [] ∧ w.statics = [] ∧ m.locals.all (·.isNumber) = true ∧
        kept code 0 m.params args f.args = true ∧ last.all (·.1 ≤ n) = true then
      match acceptAllTerm m.params f.args, acceptAllTerm m.locals f.locals with
      | some a, some b => need (a.mkAnd b) (observeAll kinds p (args ++ (f.args ++ f.locals)) none l.observe w fun env _ =>
        match annotation l env with
        | some (d, v, t) => .done (d.mkAnd (v.mkAnd ((Term.mkLe (.lit 0) t).mkAnd (match last with
          | some (i, t0) => if i = n then t.mkLt t0 else .tt
          | none => .tt))))
        | none => .fail)
      | _, _ => .fail
    else .fail

/-- The run from the start of the method to its end or to the first head. -/
def firstVC (c : Contract) (asked : Asked) (loops : List Invariant) (p : Program) (fuel : Nat) : VC :=
  match start c.params 0, p.image.method p.image.entry, assoc p.codes p.image.entry with
  | some (args, known), some m, some code => opening c asked p m c.params args known fun e w =>
      enterVC p p.image.entry args fun f =>
        runX c.params p (fun x => e == some x) (raising e) (fun pc => loops.any (·.head == pc)) (arriving loops p m code c.params args none) false fuel f w (closing c p c.params args e)
  | _, _, _ => .fail

/-- One round of the `n`-th loop. -/
def roundVC (c : Contract) (asked : Asked) (loops : List Invariant) (p : Program) (fuel n : Nat) : VC :=
  match p.image.method p.image.entry, assoc p.codes p.image.entry, loops[n]? with
  | some m, some code, some l =>
    let kinds := c.params ++ (m.params ++ m.locals)
    match start kinds 0 with
    | some (all, known) =>
      let args := all.take c.params.length
      let state := all.drop c.params.length
      opening c asked p m kinds args known fun e w =>
        observeAll kinds p all none l.observe w fun env w => match annotation l env with
          | some (d, v, t) =>
            let holds := d.mkAnd (v.mkAnd (Term.mkLe (.lit 0) t))
            .assume holds (runX kinds p (fun x => e == some x) (raising e) (fun pc => loops.any (·.head == pc)) (arriving loops p m code kinds args (some (n, t))) true fuel
              ⟨m, code, current code 0 args (state.take m.params.length), state.drop m.params.length, [], l.head⟩
              { w with path := learn w.path holds true } (closing c p kinds args e))
          | none => .fail
    | none => .fail
  | _, _, _ => .fail

def allVC (c : Contract) (asked : Asked) (loops : List Invariant) (p : Program) (fuel : Nat) : List VC :=
  firstVC c asked loops p fuel :: (List.range loops.length).map (roundVC c asked loops p fuel)

/-! ## Soundness -/

theorem read_plain {c : Contract} (h : c.items.isEmpty = true) (i : Image) (v : View) : c.read i v = c.observe.map (·.read i v) := by
  simp only [Contract.read]; cases hc : c.items <;> simp_all

section
variable {E : Env} {p : Program}

/-- A condition that was translated holds exactly if its term does. -/
theorem truth_sound {env : List (Ty × Option Term)} {vs : List Val} {result : Option (Ty × Term)} {r : Option Val} (he : EnvRep E env vs)
    (hres : ∀ ty t, result = some (ty, t) → ∃ v, r = some v ∧ ValRep E ty t v) {e : Expr} {d v : Term}
    (h : translate env result e = some (.bool, d, v)) : Selvage.Holds vs r e ↔ E.prop (d.mkAnd v) := by
  have hm := translate_sound he hres e h
  rw [prop_mkAnd]; unfold Selvage.Holds
  constructor
  · intro hr
    by_cases hd : E.prop d
    · obtain ⟨x, hx, b, rfl, hb⟩ := hm.1 hd
      rw [hr] at hx; cases hx
      exact ⟨hd, hb.mp rfl⟩
    · obtain ⟨e, he⟩ := hm.2 hd
      rw [hr] at he; cases he
  · intro ⟨hd, hv⟩
    obtain ⟨x, hx, b, rfl, hb⟩ := hm.1 hd
    rw [hx, hb.mpr hv]

theorem outcomeVC_sound {env : List (Ty × Option Term)} {vs : List Val} (he : EnvRep E env vs) {W : World} {k : Option Exn → SWorld → VC}
    (asked : Asked) {e : Option Exn} {w : SWorld} (hr : Rep E w W) (h : (outcomeVC env k asked e w).holds E) :
    ∃ e' w', outcome vs asked e = some e' ∧ w.Same w' ∧ Rep E w' W ∧ (k e' w').holds E := by
  induction asked generalizing e w with
  | nil => exact ⟨e, w, rfl, .refl w, hr, h⟩
  | cons t rest ih =>
    obtain ⟨x, c⟩ := t
    simp only [outcomeVC] at h
    split at h
    case h_2 => exact h.elim
    rename_i d v ht
    obtain ⟨hd, h⟩ := need_sound h
    obtain ⟨b, w1, hs, hp, hb, h⟩ := branch_sound hr.path h
    have hr1 := hr.same hs hp
    obtain ⟨y, hy, b', rfl, hb'⟩ := (translate_sound (r := none) he (by intro ty t h; cases h) c ht).1 hd
    have : b' = b := by rw [Bool.eq_iff_iff, hb', hb]
    subst this
    cases b' with
    | true =>
      simp only [ite_true] at h
      split at h
      · rename_i hx
        obtain ⟨e', w2, h1, h2, h3, h4⟩ := ih hr1 h
        exact ⟨e', w2, by simp only [outcome, hy, hx, ite_true]; exact h1, hs.trans h2, h3, h4⟩
      · exact h.elim
    | false =>
      simp only [Bool.false_eq_true, ite_false] at h
      obtain ⟨e', w2, h1, h2, h3, h4⟩ := ih hr1 h
      exact ⟨e', w2, by simp only [outcome, hy]; exact h1, hs.trans h2, h3, h4⟩

theorem opening_sound (hi : p.image = E.image) (hE : E.world.Ok E.image) {c : Contract} {asked : Asked} {m : Method} {args : List SVal} {known : Term}
    {k : Option Exn → SWorld → VC} (hknown : E.prop known) (hok : ∀ n, AllOk E n args)
    (hthis : m.isStatic = false → (args.map (SVal.den E)).head? ≠ some (.ref none))
    (hreq : Selvage.Holds (c.read E.image ⟨args.map (SVal.den E), E.world.heap, E.world.heap, none⟩) none c.requires)
    (h : (opening c asked p m E.params args known k).holds E) :
    ∃ e w, outcome (c.read E.image ⟨args.map (SVal.den E), E.world.heap, E.world.heap, none⟩) asked none = some e ∧
      Rep E w E.world ∧ w.news = [] ∧ (k e w).holds E := by
  have htrue : E.prop (thisTerm m.isStatic args) := by
    unfold thisTerm
    split
    · split
      · simp [Env.prop]
      · rename_i l rest hs
        simp only [Env.prop, isNull_iff]
        intro hl
        exact hthis (by simpa using hs) (by simp [SVal.den, hl])
    · simp [Env.prop]
  unfold opening at h
  split at h
  · exact h.elim
  rename_i hitems
  have hread := read_plain (by simpa using hitems : c.items.isEmpty = true)
  rw [hread] at hreq ⊢
  replace h := h hknown htrue
  have hp0 : PathOk E (learn [] (thisTerm m.isStatic args) true) := learn_sound (by intro e he; cases he) (by simpa using htrue)
  obtain ⟨env, w1, hs1, hr1, h, henv⟩ := observeAll_sound hi hE (result := none) (initial_rep hp0 (by intro r h; cases h)) (hok _) (by intro u hu; cases hu) h
  simp only [viewOf, Option.map_none] at henv
  split at h
  case h_2 => exact h.elim
  rename_i d v htr
  have hdv := (truth_sound (r := none) henv (by intro ty t h; cases h) htr).mp hreq
  replace h := h hdv
  have hs2 : w1.Same { w1 with path := learn w1.path (d.mkAnd v) true } := ⟨rfl, rfl, rfl, rfl⟩
  obtain ⟨e, w2, h1, h2, h3, h4⟩ := outcomeVC_sound henv asked (hr1.same hs2 (learn_sound hr1.path (by simpa using hdv))) h
  exact ⟨e, w2, h1, h3, by rw [h2.news, hs2.news, hs1.news], h4⟩

theorem closing_sound (hi : p.image = E.image) (hE : E.world.Ok E.image) {c : Contract} {args : List SVal} {e : Option Exn} (hok : ∀ n, AllOk E n args)
    {r : Option SVal} {w : SWorld} {W : World} (hr : Rep E w W) (hrok : OptOk E w.news.length r) (h : (closing c p E.params args e r w).holds E) :
    e = none ∧ Selvage.Holds (c.read E.image ⟨args.map (SVal.den E), E.world.heap, W.heap, r.map (SVal.den E)⟩)
      (resultVal c.returns (r.map (SVal.den E))) c.ensures := by
  unfold closing at h
  split at h
  · exact h.elim
  rename_i he
  simp only [Bool.or_eq_true, Bool.not_eq_true', not_or, Bool.not_eq_false, Bool.not_eq_true] at he
  rw [read_plain he.2]
  refine ⟨by simpa using he.1, ?_⟩
  obtain ⟨env, w4, _, _, h, henv⟩ := observeAll_sound hi hE hr (hok _) hrok h
  split at h
  case h_2 => exact h.elim
  rename_i t ht
  split at h
  case h_2 => exact h.elim
  rename_i d v htr
  exact (truth_sound henv (scalar_sound hrok ht) htr).mpr h

def Kept (c : Code) : Nat → List Kind → List Value → List Value → Prop
  | _, [], [], [] => True
  | n, k :: ks, a :: as, b :: bs => (if c.assigns n then k.isNumber = true else a = b) ∧ Kept c (n + 1) ks as bs
  | _, _, _, _ => False

/-- The run is at the head of the loop, the invariant holds, and `n` is the measure. -/
structure AtLoop (p : Program) (m : Method) (code : Code) (l : Invariant) (args : List Value) (W : World) (g : Frame) (n : Int) : Prop where
  method : g.method = m
  sameCode : g.code = code
  stack : g.stack = []
  pc : g.pc = l.head
  argsFit : acceptAll m.params g.args = true
  localsFit : acceptAll m.locals g.locals = true
  kept : Kept code 0 m.params args g.args
  numbers : m.locals.all (·.isNumber) = true
  invariant : Selvage.Holds (l.observe.map (·.read p.image ⟨args ++ (g.args ++ g.locals), W.heap, W.heap, none⟩)) none l.invariant
  measure : ∃ v, eval (l.observe.map (·.read p.image ⟨args ++ (g.args ++ g.locals), W.heap, W.heap, none⟩)) none l.measure = .ok v ∧ numberOf v.ty v = some n
  low : 0 ≤ n

theorem kept_sound {c : Code} : ∀ {ks : List Kind} {n : Nat} {as bs : List SVal}, kept c n ks as bs = true →
    Kept c n ks (as.map (SVal.den E)) (bs.map (SVal.den E))
  | [], _, [], [], _ => trivial
  | k :: ks, n, a :: as, b :: bs, h => by
    simp only [kept, Bool.and_eq_true] at h
    refine ⟨?_, kept_sound h.2⟩
    have h1 := h.1
    split at h1
    · rename_i hc; simp only [hc, ite_true]; exact h1
    · rename_i hc; simp only [hc]; rw [of_decide_eq_true h1]; simp
  | [], _, _ :: _, _, h => by simp [kept] at h
  | [], _, [], _ :: _, h => by simp [kept] at h
  | _ :: _, _, [], _, h => by simp [kept] at h
  | _ :: _, _, _ :: _, [], h => by simp [kept] at h

theorem number_kind {i : Image} {heap : List Obj} {k : Kind} {v : Value} (hk : k.isNumber = true) (h : k.accepts v = true) : HasKind i heap k v := by
  unfold Kind.accepts at h
  split at h <;> simp_all [Kind.isNumber, HasKind]
  all_goals simp [wide, signed, h]

theorem kept_kinds {i : Image} {heap : List Obj} {c : Code} : ∀ {ks : List Kind} {n : Nat} {as bs : List Value}, ArgsOk i heap ks as →
    Kept c n ks as bs → acceptAll ks bs = true → ArgsOk i heap ks bs
  | [], _, _, [], _, _, _ => .nil
  | k :: ks, n, _, b :: bs, .cons ha has, h, hb => by
    simp only [acceptAll, Bool.and_eq_true] at hb
    refine .cons ?_ (kept_kinds has h.2 hb.2)
    have h1 := h.1
    split at h1
    · exact number_kind h1 hb.1
    · rw [← h1]; exact ha
  | [], _, _, _ :: _, .nil, h, _ => h.elim
  | _ :: _, _, _, [], .cons _ _, h, _ => h.elim

theorem numbers_kinds {i : Image} {heap : List Obj} : ∀ {ks : List Kind} {vs : List Value}, ks.all (·.isNumber) = true → acceptAll ks vs = true →
    ArgsOk i heap ks vs
  | [], [], _, _ => .nil
  | k :: ks, v :: vs, h, hv => by
    simp only [List.all_cons, Bool.and_eq_true] at h
    simp only [acceptAll, Bool.and_eq_true] at hv
    exact .cons (number_kind h.1 hv.1) (numbers_kinds h.2 hv.2)
  | [], _ :: _, _, hv => by simp [acceptAll] at hv
  | _ :: _, [], _, hv => by simp [acceptAll] at hv

theorem ArgsOk.append {i : Image} {heap : List Obj} {ks ls : List Kind} {vs us : List Value} (h : ArgsOk i heap ks vs) (h' : ArgsOk i heap ls us) :
    ArgsOk i heap (ks ++ ls) (vs ++ us) := by
  induction h with
  | nil => exact h'
  | cons hk _ ih => exact .cons hk ih

theorem ArgsOk.length {i : Image} {heap : List Obj} {ks : List Kind} {vs : List Value} (h : ArgsOk i heap ks vs) : vs.length = ks.length := by
  induction h with
  | nil => rfl
  | cons _ _ ih => simp [ih]

theorem current_den {c : Code} : ∀ {ks : List Kind} {n : Nat} {as bs : List SVal}, Kept c n ks (as.map (SVal.den E)) (bs.map (SVal.den E)) →
    (current c n as bs).map (SVal.den E) = bs.map (SVal.den E)
  | [], _, [], [], _ => rfl
  | k :: ks, n, a :: as, b :: bs, h => by
    simp only [current, List.map_cons, current_den h.2, List.cons.injEq, and_true]
    have h1 := h.1
    split at h1
    · rename_i hc; simp [hc]
    · rename_i hc; simp [hc, h1]
  | [], _, _ :: _, _, h => h.elim
  | [], _, [], _ :: _, h => h.elim
  | _ :: _, _, [], _, h => h.elim
  | _ :: _, _, _ :: _, [], h => h.elim

theorem current_ok {c : Code} {n : Nat} : ∀ {i : Nat} {as bs : List SVal}, AllOk E n as → AllOk E n bs → AllOk E n (current c i as bs)
  | i, a :: as, b :: bs, ha, hb => by
    refine AllOk.cons ?_ (current_ok ha.tail hb.tail)
    split
    · exact hb.head
    · exact ha.head
  | _, [], _, _, _ => by intro v hv; cases hv
  | _, _ :: _, [], _, _ => by intro v hv; cases hv

theorem annotation_sound {l : Invariant} {env : List (Ty × Option Term)} {vs : List Val} (he : EnvRep E env vs) {d v t : Term}
    (h : annotation l env = some (d, v, t)) :
    (E.prop d → (Selvage.Holds vs none l.invariant ↔ E.prop v) ∧ ∃ x, eval vs none l.measure = .ok x ∧ numberOf x.ty x = some (E.int t)) ∧
    (∀ x, Selvage.Holds vs none l.invariant → eval vs none l.measure = .ok x → E.prop d) := by
  unfold annotation at h
  split at h
  case h_2 => cases h
  rename_i d1 v1 ty d2 t2 h1 h2
  split at h
  · cases h
  rename_i hty
  cases h
  have m1 := truth_sound (r := none) he (by intro ty t h; cases h) h1
  have m2 := translate_sound (r := none) he (by intro ty t h; cases h) l.measure h2
  rw [prop_mkAnd] at m1
  constructor
  · intro hd
    rw [prop_mkAnd] at hd
    refine ⟨m1.trans ⟨fun h => h.2, fun h => ⟨hd.1, h⟩⟩, ?_⟩
    obtain ⟨x, hx, hrep⟩ := m2.1 hd.2
    exact ⟨x, hx, by rw [hrep.ty]; exact (hrep.number hty).1⟩
  · intro x hinv hx
    rw [prop_mkAnd]
    refine ⟨(m1.mp hinv).1, ?_⟩
    by_cases hd : E.prop d2
    · exact hd
    · obtain ⟨e, he⟩ := m2.2 hd
      rw [hx] at he; cases he

theorem loopAt_sound {pc : Nat} : ∀ {loops : List Invariant} {n j : Nat} {l : Invariant}, loopAt pc loops n = some (j, l) →
    n ≤ j ∧ loops[j - n]? = some l ∧ l.head = pc
  | [], _, _, _, h => by cases h
  | a :: rest, n, j, l, h => by
    simp only [loopAt] at h
    split at h
    · cases h; rename_i hp; exact ⟨Nat.le_refl _, by simp, hp⟩
    · obtain ⟨h1, h2, h3⟩ := loopAt_sound h
      refine ⟨by omega, ?_, h3⟩
      have : j - n = (j - (n + 1)) + 1 := by omega
      rw [this]; simpa using h2

theorem unchanged {w : SWorld} {W : World} (hr : Rep E w W) (hn : w.news.length = 0) (hw : w.writes = []) (hs : w.statics = []) : W = E.world := by
  have hheap : W.heap = E.world.heap := by
    apply List.ext_getElem?
    intro a
    cases ho : E.world.heap[a]? with
    | none =>
      rw [List.getElem?_eq_none_iff] at ho ⊢
      have := hr.size; omega
    | some o => cases o with
      | delegate t m => exact hr.delegates a t m ho
      | items l k vs => exact hr.arrays a l k vs ho
      | reverseIterator xs => exact hr.iterators a xs ho
      | comparer t m => exact hr.comparers a t m ho
      | inst exact types values =>
        obtain ⟨values', h1, h2⟩ := hr.old a exact types values ho
        rw [h1]; congr 2; funext f; rw [h2 f, hw]; rfl
  have hstat : W.statics = E.world.statics := by funext t; rw [hr.statics t, hs]; rfl
  cases W; cases hE : E.world; simp_all

theorem arriving_sound (hi : p.image = E.image) (hE : E.world.Ok E.image) {loops : List Invariant} {m : Method} {code : Code} {args : List SVal}
    {last : Option (Nat × Term)} {f : SFrame} {w : SWorld} {W : World} (hr : Rep E w W) (ha : AllOk E w.news.length args) (hf : f.Ok E w.news.length)
    (h : (arriving loops p m code E.params args last f w).holds E) :
    W = E.world ∧ ∃ (j : Nat) (l : Invariant) (n : Int), loops[j]? = some l ∧ AtLoop p m code l (args.map (SVal.den E)) W (f.den E) n ∧
      ∀ i t, last = some (i, t) → i ≤ j ∧ (i = j → n < E.int t) := by
  unfold arriving at h
  split at h
  · exact h.elim
  rename_i j l hl
  obtain ⟨_, hget, hpc⟩ := loopAt_sound hl
  split at h
  case isFalse => exact h.elim
  rename_i hc
  obtain ⟨hstack, hmethod, hcode, hnews, hwrites, hstatics, hnum, hkept, hlast⟩ := hc
  have hW := unchanged hr hnews hwrites hstatics
  split at h
  case h_2 => exact h.elim
  rename_i a b hacc hacc'
  obtain ⟨hab, h⟩ := need_sound h
  rw [prop_mkAnd] at hab
  have hall : AllOk E w.news.length (args ++ (f.args ++ f.locals)) := by
    intro v hv
    simp only [List.mem_append] at hv
    rcases hv with hv | hv | hv
    · exact ha v hv
    · exact hf.args v hv
    · exact hf.locals v hv
  obtain ⟨env, w1, _, _, h, henv⟩ := observeAll_sound hi hE (result := none) hr hall (by intro u hu; cases hu) h
  simp only [viewOf, Option.map_none, List.map_append] at henv
  split at h
  case h_2 => exact h.elim
  rename_i d v t hann
  have hd := (prop_mkAnd E _ _).mp h
  have hv := (prop_mkAnd E _ _).mp hd.2
  have ht := (prop_mkAnd E _ _).mp hv.2
  obtain ⟨hinv, x, hx, hxn⟩ := (annotation_sound henv hann).1 hd.1
  rw [hW] at hinv hx
  refine ⟨hW, j, l, E.int t, by simpa using hget, ?_, ?_⟩
  · refine ⟨hmethod, hcode, by simp [SFrame.den, hstack], by simp [SFrame.den, hpc], acceptAll_sound hacc hab.1, acceptAll_sound hacc' hab.2,
      kept_sound hkept, hnum, ?_, ⟨x, ?_, hxn⟩, ?_⟩
    · rw [hW, hi]; exact hinv.mpr hv.1
    · rw [hW, hi]; exact hx
    · have := ht.1; rw [prop_mkLe] at this; simpa [Env.int] using this
  · intro i t0 he
    subst he
    refine ⟨by simpa using hlast, fun hij => ?_⟩
    have := ht.2
    simp only [hij, ite_true, prop_mkLt] at this
    exact this
end

/-- What every start of the rule gives. -/
structure Begun (c : Contract) (p : Program) (args : List Value) (W : World) : Prop where
  world : W.Ok p.image
  fits : ArgsOk p.image W.heap c.params args
  this : (p.image.method p.image.entry).any (!·.isStatic) = true → args.head? ≠ some (.ref none)
  requires : Selvage.Holds (c.read p.image ⟨args, W.heap, W.heap, none⟩) none c.requires

/-- The run from here ends as asked, or it comes to a head. -/
def Goes (c : Contract) (asked : Asked) (loops : List Invariant) (p : Program) (m : Method) (code : Code) (args : List Value) (W : World) (g : Frame)
    (next : Nat → Int → Prop) : Prop :=
  EndsAs c p args W g (outcome (c.read p.image ⟨args, W.heap, W.heap, none⟩) asked none) ∨
  ∃ (j : Nat) (l : Invariant) (n : Int) (g' : Frame), loops[j]? = some l ∧ AtLoop p m code l args W g' n ∧ next j n ∧ ∀ r, Ends p g' W r → Ends p g W r

theorem ran_goes {E : Env} {p : Program} (hi : p.image = E.image) (hE : E.world.Ok E.image) {c : Contract} {asked : Asked} {loops : List Invariant} {m : Method} {code : Code}
    {args : List SVal} (hok : ∀ n, AllOk E n args) {last : Option (Nat × Term)} {e : Option Exn} {n : Nat} {g : Frame}
    (he : outcome (c.read E.image ⟨args.map (SVal.den E), E.world.heap, E.world.heap, none⟩) asked none = some e)
    (h : Ran E p (raising e) (arriving loops p m code E.params args last) (closing c p E.params args e) n g E.world) :
    Goes c asked loops p m code (args.map (SVal.den E)) E.world g fun j n => ∀ i t, last = some (i, t) → i ≤ j ∧ (i = j → n < E.int t) := by
  unfold Goes
  rw [hi, he]
  cases h with
  | returned v w' W' h1 h2 h3 h4 h5 =>
    obtain ⟨rfl, h⟩ := closing_sound hi hE hok h2 h3 h5
    exact .inl ⟨_, W', h1, by rw [hi]; exact h⟩
  | threw x w' W' h1 _ _ h =>
    unfold raising at h
    split at h
    · rename_i hx; subst hx; exact .inl ⟨W', h1⟩
    · exact h.elim
  | cut f' w' W' h1 h2 h3 h4 h5 =>
    obtain ⟨hW, j, l, n, h6, h7, h8⟩ := arriving_sound hi hE h2 (hok _) h3 h5
    subst hW
    exact .inr ⟨j, l, n, _, h6, h7, h8, h1⟩

theorem firstVC_sound {c : Contract} {asked : Asked} {loops : List Invariant} {p : Program} {fuel : Nat} {args : List Value} {W : World} (s : Begun c p args W)
    (h : ∀ E, (firstVC c asked loops p fuel).holds E) :
    ∃ m code frame, p.image.method p.image.entry = some m ∧ assoc p.codes p.image.entry = some code ∧ enter p p.image.entry args = some frame ∧
      Goes c asked loops p m code args W frame fun _ _ => True := by
  have h := h { image := p.image, params := c.params, args := args, world := W }
  generalize hEdef : ({ image := p.image, params := c.params, args := args, world := W } : Env) = E at h
  have hi : p.image = E.image := by rw [← hEdef]
  have hparams : c.params = E.params := by rw [← hEdef]
  have hargs : args = E.args := by rw [← hEdef]
  have hworld : W = E.world := by rw [← hEdef]
  have hE : E.world.Ok E.image := by rw [← hEdef]; exact s.world
  unfold firstVC at h
  split at h
  case h_2 => exact h.elim
  rename_i vs known m code hstart hm hcode
  rw [hparams] at hstart h
  obtain ⟨hknown, hden, hok⟩ := start_sound (by rw [← hEdef]; exact s.fits) hstart
  have hthis := s.this
  have hreq := s.requires
  rw [hargs, ← hden] at hthis
  rw [hargs, ← hden, hworld, hi] at hreq
  obtain ⟨e, w, he, hr, hnews, h⟩ := opening_sound hi hE hknown hok (fun hs => hthis (by simp [hm, hs])) hreq h
  obtain ⟨f, hf, hfok, h⟩ := enterVC_sound (hok w.news.length) h
  refine ⟨m, code, f.den E, hm, hcode, by rw [hargs, ← hden]; exact hf, ?_⟩
  have := ran_goes hi hE hok he (runX_sound hi hE (fun r hr => by subst hEdef; cases hr) fuel hr hfok h)
  rw [hargs, ← hden, hworld]
  rcases this with h | ⟨j, l, n, g, h1, h2, _, h3⟩
  · exact .inl h
  · exact .inr ⟨j, l, n, g, h1, h2, trivial, h3⟩

theorem roundVC_sound {c : Contract} {asked : Asked} {loops : List Invariant} {p : Program} {fuel : Nat} {args : List Value} {W : World} (s : Begun c p args W)
    {m : Method} {code : Code} (hm : p.image.method p.image.entry = some m) (hcode : assoc p.codes p.image.entry = some code) (hsame : m.params = c.params)
    {i : Nat} {l : Invariant} (hl : loops[i]? = some l) {n : Int} {g : Frame} (hg : AtLoop p m code l args W g n)
    (h : ∀ E, (roundVC c asked loops p fuel i).holds E) :
    Goes c asked loops p m code args W g fun j n' => i ≤ j ∧ (i = j → n' < n) := by
  have hkinds : ArgsOk p.image W.heap (c.params ++ (m.params ++ m.locals)) (args ++ (g.args ++ g.locals)) :=
    s.fits.append ((kept_kinds (by rw [hsame]; exact s.fits) hg.kept hg.argsFit).append (numbers_kinds hg.numbers hg.localsFit))
  have hlen := s.fits.length
  have hlen' : g.args.length = m.params.length := (kept_kinds (by rw [hsame]; exact s.fits) hg.kept hg.argsFit : ArgsOk p.image W.heap _ _).length
  have h := h { image := p.image, params := c.params ++ (m.params ++ m.locals), args := args ++ (g.args ++ g.locals), world := W }
  generalize hEdef : ({ image := p.image, params := c.params ++ (m.params ++ m.locals), args := args ++ (g.args ++ g.locals), world := W } : Env) = E at h
  have hi : p.image = E.image := by rw [← hEdef]
  have hparams : c.params ++ (m.params ++ m.locals) = E.params := by rw [← hEdef]
  have hargs : args ++ (g.args ++ g.locals) = E.args := by rw [← hEdef]
  have hworld : W = E.world := by rw [← hEdef]
  have hE : E.world.Ok E.image := by rw [← hEdef]; exact s.world
  unfold roundVC at h
  simp only [hm, hcode, hl, hparams] at h
  split at h
  case h_2 => exact h.elim
  rename_i all known hstart
  obtain ⟨hknown, hden, hok⟩ := start_sound (by rw [← hEdef]; exact hkinds) hstart
  have hall : all.map (SVal.den E) = args ++ (g.args ++ g.locals) := by rw [hden, hargs]
  have h0 : (all.take c.params.length).map (SVal.den E) = args := by rw [List.map_take, hall, ← hlen]; simp
  have h1 : (all.drop c.params.length).map (SVal.den E) = g.args ++ g.locals := by rw [List.map_drop, hall, ← hlen]; simp
  have h2 : ((all.drop c.params.length).take m.params.length).map (SVal.den E) = g.args := by rw [List.map_take, h1, ← hlen']; simp
  have h3 : ((all.drop c.params.length).drop m.params.length).map (SVal.den E) = g.locals := by rw [List.map_drop, h1, ← hlen']; simp
  have take_ok (k n : Nat) (l : List SVal) (h : AllOk E n l) : AllOk E n (l.take k) := fun v hv => h v (List.mem_of_mem_take hv)
  have drop_ok (k n : Nat) (l : List SVal) (h : AllOk E n l) : AllOk E n (l.drop k) := fun v hv => h v (List.mem_of_mem_drop hv)
  have hthis := s.this
  have hreq := s.requires
  rw [← h0] at hthis
  rw [← h0, hworld, hi] at hreq
  obtain ⟨e, w, he, hr, hnews, h⟩ := opening_sound hi hE hknown (fun n => take_ok _ n _ (hok n)) (fun hs => hthis (by simp [hm, hs])) hreq h
  obtain ⟨env, w1, hs1, hr1, h, henv⟩ := observeAll_sound hi hE (result := none) hr (hok _) (by intro u hu; cases hu) h
  simp only [viewOf, Option.map_none, hall] at henv
  split at h
  case h_2 => exact h.elim
  rename_i d v t hann
  have hinv := hg.invariant
  obtain ⟨x, hx, hxn⟩ := hg.measure
  rw [hworld, hi] at hinv hx
  have hd := (annotation_sound henv hann).2 x hinv hx
  obtain ⟨hiff, x', hx', hxn'⟩ := (annotation_sound henv hann).1 hd
  rw [hx] at hx'; cases hx'
  rw [hxn] at hxn'
  have hnt : n = E.int t := by simpa using hxn'
  have hlow := hg.low
  have hholds : E.prop (d.mkAnd (v.mkAnd (Term.mkLe (.lit 0) t))) := by
    rw [prop_mkAnd, prop_mkAnd, prop_mkLe]
    exact ⟨hd, hiff.mp hinv, by simp only [Env.int]; omega⟩
  replace h := h hholds
  have hframe : SFrame.den E ⟨m, code, current code 0 (all.take c.params.length) ((all.drop c.params.length).take m.params.length),
      (all.drop c.params.length).drop m.params.length, [], l.head⟩ = g := by
    have hk : (current code 0 (all.take c.params.length) ((all.drop c.params.length).take m.params.length)).map (SVal.den E) = g.args := by
      rw [current_den (ks := m.params) (by rw [h0, h2]; exact hg.kept), h2]
    have parts : g = ⟨g.method, g.code, g.args, g.locals, g.stack, g.pc⟩ := rfl
    refine Eq.trans ?_ parts.symm
    simp only [SFrame.den, hk, h3, List.map_nil, hg.method, hg.sameCode, hg.stack, hg.pc]
  have hs2 : w1.Same { w1 with path := learn w1.path (d.mkAnd (v.mkAnd (Term.mkLe (.lit 0) t))) true } := ⟨rfl, rfl, rfl, rfl⟩
  have hran := runX_sound hi hE (fun r hr => by subst hEdef; cases hr) fuel (hr1.same hs2 (learn_sound hr1.path (by simpa using hholds)))
    ⟨current_ok (take_ok _ _ _ (hok _)) (take_ok _ _ _ (drop_ok _ _ _ (hok _))), drop_ok _ _ _ (drop_ok _ _ _ (hok _)), by intro v hv; cases hv⟩ h
  rw [hframe] at hran
  have := ran_goes hi hE (fun n => take_ok _ n _ (hok n)) he hran
  rw [h0, ← hworld] at this
  rcases this with h | ⟨j, l', n', g', h1, h2, h3, h4⟩
  · exact .inl h
  · exact .inr ⟨j, l', n', g', h1, h2, by have := h3 i t rfl; rw [hnt]; exact this, h4⟩

theorem EndsAs.before {c : Contract} {p : Program} {args : List Value} {W : World} {g g' : Frame} {o : Option (Option Exn)}
    (h : ∀ r, Ends p g' W r → Ends p g W r) (he : EndsAs c p args W g' o) : EndsAs c p args W g o := by
  match o, he with
  | some none, ⟨v, w', h1, h2⟩ => exact ⟨v, w', h _ h1, h2⟩
  | some (some e), ⟨w', he⟩ => exact ⟨w', h _ he⟩

/-- Every round makes the measure smaller or goes on to a later loop, so the run ends. -/
theorem loop_ends {c : Contract} {asked : Asked} {loops : List Invariant} {p : Program} {fuel : Nat} {args : List Value} {W : World} (s : Begun c p args W)
    {m : Method} {code : Code} (hm : p.image.method p.image.entry = some m) (hcode : assoc p.codes p.image.entry = some code) (hsame : m.params = c.params)
    (h : ∀ i, i < loops.length → ∀ E, (roundVC c asked loops p fuel i).holds E) (i : Nat) (l : Invariant) (hl : loops[i]? = some l) (n : Int) (g : Frame)
    (hg : AtLoop p m code l args W g n) :
    EndsAs c p args W g (outcome (c.read p.image ⟨args, W.heap, W.heap, none⟩) asked none) := by
  have hlt : i < loops.length := by
    rcases Nat.lt_or_ge i loops.length with h | h
    · exact h
    · rw [List.getElem?_eq_none h] at hl; cases hl
  rcases roundVC_sound s hm hcode hsame hl hg (h i hlt) with h' | ⟨j, l', n', g', h1, h2, h3, h4⟩
  · exact h'
  · have hlow := h2.low
    have : loops.length - j < loops.length - i ∨ loops.length - j = loops.length - i ∧ n'.toNat < n.toNat := by
      rcases Nat.lt_or_ge i j with hij | hij
      · left; omega
      · have e : i = j := by omega
        have := h3.2 e
        right; exact ⟨by rw [e], by omega⟩
    exact (loop_ends s hm hcode hsame h j l' h1 n' g' h2).before h4
termination_by (loops.length - i, n.toNat)
decreasing_by
  rcases this with h | ⟨h, h'⟩
  · exact Prod.Lex.left _ _ h
  · rw [h]; exact Prod.Lex.right _ h'

theorem allVC_sound {c : Contract} {asked : Asked} {loops : List Invariant} {p : Program} {fuel : Nat}
    (htypes : ∀ m, p.image.method p.image.entry = some m → m.params = c.params) (h : ∀ vc ∈ allVC c asked loops p fuel, ∀ E, vc.holds E) : HoldsT c asked p := by
  intro args W hW hA hthis hreq
  have s : Begun c p args W := ⟨hW, hA, hthis, hreq⟩
  obtain ⟨m, code, frame, hm, hcode, hf, hgo⟩ := firstVC_sound s (h _ (List.mem_cons_self ..))
  refine ⟨frame, hf, ?_⟩
  rcases hgo with h' | ⟨j, l, n, g, h1, h2, _, h4⟩
  · exact h'
  · refine (loop_ends (fuel := fuel) s hm hcode (htypes m hm) (fun i hi => h _ ?_) j l h1 n g h2).before h4
    exact List.mem_cons_of_mem _ (List.mem_map.mpr ⟨i, List.mem_range.mpr hi, rfl⟩)

theorem load_image {body : Image} {p : Program} (h : load body = some p) : p.image = body := by
  unfold load at h
  cases hl : loadAll body body.methods with
  | none => rw [hl] at h; cases h
  | some codes =>
    simp only [hl, Option.bind_some] at h
    cases h; rfl

/-- The conditions of a rule with exceptions, loops or both give the rule. -/
theorem throwing {c : Contract} {asked : Asked} {loops : List Invariant} {body : Image} {p : Program} {fuel : Nat} (hload : load body = some p)
    (hvalid : p.valid = true) (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true)
    (h : ∀ vc ∈ allVC c asked loops p fuel, ∀ E, vc.holds E) : c.Throwing asked body := by
  refine ⟨p, hload, hvalid, htypes, allVC_sound (fun m hm => ?_) h⟩
  rw [load_image hload] at hm
  simp only [hm, Option.any_some, Bool.and_eq_true, beq_iff_eq] at htypes
  exact htypes.1

/-- The same for a rule without exceptions; its statement does not mention the loops. -/
theorem looping {c : Contract} {loops : List Invariant} {body : Image} {p : Program} {fuel : Nat} (hload : load body = some p)
    (hvalid : p.valid = true) (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true)
    (h : ∀ vc ∈ allVC c [] loops p fuel, ∀ E, vc.holds E) : c.Obligation body := by
  obtain ⟨q, h1, h2, h3, h4⟩ := throwing hload hvalid htypes h
  exact ⟨q, h1, h2, h3, h4.plain⟩

end Selvage.Program
