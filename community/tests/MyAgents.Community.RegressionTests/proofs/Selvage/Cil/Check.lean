import Selvage.Cil.Semantics

/-!
# Executable check for concrete arguments (ADR-04)

For a fixed argument list, `checkAt` runs the method and evaluates the contract. The kernel
evaluates it with `decide +kernel`; `checkAt_sound` turns a `true` into the statement that
`Holds` asks for at these arguments. The proof generator uses it for finite cases (bool
parameters, state transitions). A `false` proves nothing and leaves the case open.
-/

namespace Selvage.Cil
open Selvage

/-- The contract value that a stack value stands for, if it has the required type. -/
def ofSVal : Ty → SVal → Option Val
  | .bool, .i32 v => if v = 0 then some (.bool false) else if v = 1 then some (.bool true) else none
  | .int32, .i32 v => some (.int32 v)
  | .int64, .i64 v => some (.int64 v)
  | .uint32, .i32 v => some (.uint32 v)
  | .uint64, .i64 v => some (.uint64 v)
  | _, _ => none

theorem ofSVal_sound {t : Ty} {v : SVal} {r : Val} (h : ofSVal t v = some r) : r.toSVal = v ∧ r.ty = t := by
  cases t <;> cases v <;> simp only [ofSVal, reduceCtorEq, Option.some.injEq] at h
  · split at h
    · rename_i h0; simp only [Option.some.injEq] at h; subst h; subst h0; exact ⟨rfl, rfl⟩
    · split at h
      · rename_i _ h1; simp only [Option.some.injEq] at h; subst h; subst h1; exact ⟨rfl, rfl⟩
      · exact absurd h (by simp)
  · subst h; exact ⟨rfl, rfl⟩
  · subst h; exact ⟨rfl, rfl⟩
  · subst h; exact ⟨rfl, rfl⟩
  · subst h; exact ⟨rfl, rfl⟩

/-- Executes the method for one concrete input and decides the contract for it. -/
def checkAt (c : Contract) (m : Method) (fuel : Nat) (args : List Val) : Bool :=
  if Selvage.Holds args none c.requires then
    match run m (args.map Val.toSVal) fuel 0 [] with
    | .returned v => match ofSVal c.returns v with
      | some r => decide (Selvage.Holds args (some r) c.ensures)
      | none => false
    | _ => false
  else true

theorem checkAt_sound {c : Contract} {m : Method} {fuel : Nat} {args : List Val}
    (h : checkAt c m fuel args = true) (pre : Selvage.Holds args none c.requires) :
    ∃ result, (∃ fuel, run m (args.map Val.toSVal) fuel 0 [] = .returned result.toSVal) ∧
      result.ty = c.returns ∧ Selvage.Holds args (some result) c.ensures := by
  unfold checkAt at h
  simp only [pre, ↓reduceIte] at h
  split at h
  · rename_i v hrun
    split at h
    · rename_i r hr
      obtain ⟨e1, e2⟩ := ofSVal_sound hr
      exact ⟨r, ⟨fuel, by rw [hrun, e1]⟩, e2, of_decide_eq_true h⟩
    · exact absurd h Bool.false_ne_true
  · exact absurd h Bool.false_ne_true

end Selvage.Cil
