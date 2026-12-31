import Selvage.Program.Rule
import Selvage.Program.Decode

/-!
# The precondition of a rule about a program can be met

`Holds` speaks about every start the precondition admits. If there were none, it would be true about any method. `Satisfiable`
says that there is one; its conditions are those of `Holds`, see `holds_iff`. The generated file names a start as data and
`Start.check` recomputes that it is one.
-/

namespace Selvage.Program
open Selvage

/-- What `Holds` assumes about a start. -/
def Admits (c : Contract) (i : Image) (args : List Value) (w : World) : Prop :=
  w.Ok i ∧ ArgsOk i w.heap c.params args ∧
    ((i.method i.entry).any (!·.isStatic) = true → args.head? ≠ some (.ref none)) ∧
    Selvage.Holds (c.read i ⟨args, w.heap, w.heap, none⟩) none c.requires

theorem holds_iff (c : Contract) (p : Program) : Holds c p ↔ ∀ args w, Admits c p.image args w →
    ∃ frame fuel v w', enter p p.image.entry args = some frame ∧ run p fuel frame w = .returned v w' ∧
      Selvage.Holds (c.read p.image ⟨args, w.heap, w'.heap, v⟩) (resultVal c.returns v) c.ensures :=
  ⟨fun h args w a => h args w a.1 a.2.1 a.2.2.1 a.2.2.2, fun h args w a b d e => h args w ⟨a, b, d, e⟩⟩

/-- The precondition is satisfiable: arguments of the declared types, on a heap as a running program can have it, lie within the contract. -/
def Contract.Satisfiable (c : Contract) (body : Image) : Prop := ∃ args w, Admits c body args w

/-- A start as data. An object is its class and the values of its fields; every other field holds zero. The arrays and lists
    (`true`), each with the type of its entries, lie on the heap after the objects. -/
structure Start where
  args : List Value
  objects : List (Nat × List (Nat × Value))
  /-- The static fields that are not null. -/
  statics : List (Nat × Value)
  arrays : List (Bool × Kind × List Value)

def Start.object (i : Image) (o : Nat × List (Nat × Value)) : Obj :=
  let values := fun t => match assoc o.2 t with
    | some v => v
    | none => match i.field t with | some f => f.kind.zero | none => .ref none
  match i.cls o.1 with
  | some c => .inst (some c.token) c.bases values
  | none => .inst none [] values

def Start.world (i : Image) (s : Start) : World :=
  ⟨s.objects.map (Start.object i) ++ s.arrays.map (fun a => .items a.1 a.2.1 a.2.2), fun t => (assoc s.statics t).getD (.ref none)⟩

def conforms (i : Image) (cls : Option Nat) (o : Obj) : Bool :=
  match cls.bind i.cls with
  | none => true
  | some c => match o with
    | .inst exact types _ => c.bases.all types.contains && (!c.isSealed || exact == some c.token)
    | _ => false

def refers (i : Image) (heap : List Obj) (cls : Option Nat) : Option Nat → Bool
  | none => true
  | some a => match heap[a]? with
    | some o => conforms i cls o
    | none => false

def hasKind (i : Image) (heap : List Obj) : Kind → Value → Bool
  | .bool, .num (.i32 b) => b == 0 || b == 1
  | .int32, .num (.i32 _) => true
  | .int64, .num (.i64 _) => true
  | .num t, .num b => wide b == t.wide && decide (t.slot.1 ≤ signed b ∧ signed b ≤ t.slot.2)
  | .ref cls, .ref r => refers i heap cls r
  | .items _ _, .ref none => true
  | .items list elem, .ref (some a) => match heap[a]? with
    | some (.items l k _) => l == list && k == elem
    | _ => false
  | .other, _ => true
  | _, _ => false

def argsOk (i : Image) (heap : List Obj) : List Kind → List Value → Bool
  | [], [] => true
  | k :: ks, v :: vs => hasKind i heap k v && argsOk i heap ks vs
  | _, _ => false

def staticOk (i : Image) (heap : List Obj) : Static → Value → Bool
  | .cache _ _, .ref none => true
  | .instance cls, .ref (some a) => refers i heap (some cls) (some a)
  | _, _ => false

def Start.check (s : Start) (c : Contract) (i : Image) : Bool :=
  let w := s.world i
  w.heap.all (fun
    | .inst _ _ values => i.fields.all fun f => hasKind i w.heap f.kind (values f.token)
    | .items _ elem items => decide (items.length ≤ 0x7FFFFFC7) && items.all (hasKind i w.heap elem)
    | _ => false) &&
  i.statics.all (fun e => staticOk i w.heap e.2 (w.statics e.1)) &&
  argsOk i w.heap c.params s.args &&
  (!(i.method i.entry).any (!·.isStatic) || s.args.head? != some (.ref none)) &&
  decide (Selvage.Holds (c.read i ⟨s.args, w.heap, w.heap, none⟩) none c.requires)

theorem conforms_sound {i cls o} (h : conforms i cls o = true) : Conforms i cls o := by
  unfold conforms at h; unfold Conforms
  split at h
  · split <;> simp_all
  · rename_i c hc
    split at h
    · rename_i exact types values
      rw [hc]
      simp only [Bool.and_eq_true, List.all_eq_true, List.contains_iff_mem, Bool.or_eq_true, Bool.not_eq_true', beq_iff_eq] at h
      exact ⟨exact, types, values, rfl, h.1, fun s => h.2.resolve_left (by simp [s])⟩
    · cases h

theorem refers_sound {i heap cls r} (h : refers i heap cls r = true) : Refers i heap cls r := by
  intro a ha; subst ha
  simp only [refers] at h
  split at h
  · rename_i o ho; exact ⟨o, ho, conforms_sound h⟩
  · cases h

theorem hasKind_sound {i heap k v} (h : hasKind i heap k v = true) : HasKind i heap k v := by
  unfold hasKind at h
  split at h
  · rename_i b
    simp only [Bool.or_eq_true, beq_iff_eq] at h
    exact h.imp (congrArg _ <| congrArg _ ·) (congrArg _ <| congrArg _ ·)
  · exact ⟨_, rfl⟩
  · exact ⟨_, rfl⟩
  · simp only [Bool.and_eq_true, beq_iff_eq, decide_eq_true_eq] at h
    exact ⟨_, rfl, h⟩
  · exact ⟨_, rfl, refers_sound h⟩
  · exact ⟨_, rfl, fun _ h => by cases h⟩
  · refine ⟨_, rfl, fun a ha => ?_⟩
    cases ha
    split at h
    · rename_i l k items at'
      simp only [Bool.and_eq_true, beq_iff_eq] at h; obtain ⟨rfl, rfl⟩ := h
      exact ⟨items, at'⟩
    · cases h
  · trivial
  · cases h

theorem argsOk_sound {i heap ks vs} (h : argsOk i heap ks vs = true) : ArgsOk i heap ks vs := by
  induction ks generalizing vs with
  | nil => cases vs with | nil => exact .nil | cons => cases h
  | cons k ks ih => cases vs with
    | nil => cases h
    | cons v vs =>
      simp only [argsOk, Bool.and_eq_true] at h
      exact .cons (hasKind_sound h.1) (ih h.2)

theorem staticOk_sound {i heap s v} (h : staticOk i heap s v = true) : s.Ok i heap v := by
  unfold staticOk at h
  split at h
  · exact ⟨none, rfl, fun _ h => by cases h⟩
  · exact ⟨_, rfl, refers_sound h⟩
  · cases h

theorem assoc_mem {α : Type} : ∀ {l : List (Nat × α)} {k v}, assoc l k = some v → (k, v) ∈ l
  | (k', v') :: rest, k, v, h => by
    simp only [assoc] at h
    split at h
    · rename_i e; cases h; subst e; exact .head _
    · exact .tail _ (assoc_mem h)

theorem Start.satisfies {c : Contract} {body : Image} (s : Start) (h : s.check c body = true) : c.Satisfiable body := by
  simp only [check, Bool.and_eq_true, List.all_eq_true, decide_eq_true_eq] at h
  obtain ⟨⟨⟨⟨heap, statics⟩, args⟩, this⟩, requires⟩ := h
  refine ⟨s.args, s.world body, ⟨?_, ?_, ?_⟩, argsOk_sound args, ?_, requires⟩
  · intro a exact types values at' f hf
    have := heap _ (List.mem_of_getElem? at')
    simp only [List.all_eq_true] at this
    exact hasKind_sound (this f hf)
  · intro a list elem items at'
    have := heap _ (List.mem_of_getElem? at')
    simp only [Bool.and_eq_true, decide_eq_true_eq, List.all_eq_true] at this
    exact ⟨this.1, fun v hv => hasKind_sound (this.2 v hv)⟩
  · intro t st found
    exact staticOk_sound (statics _ (assoc_mem found))
  · intro isInst
    simpa [isInst] using this

end Selvage.Program
