/-!
# Finite traversal of two sources

Events record calls, including a call which throws. The unconsumed suffix represents the
enumerator state. Only the branch in which both advances succeeded reads the two currents.
A fault cuts the trace at the failing call and unwinds the acquired resources.
-/
namespace Selvage.Program.Finite

inductive Event where
  | openL | openR | moveL | moveR | readL | readR | closeR | closeL
  deriving DecidableEq, Repr
open Event

abbrev Trace := Option Bool × List Event

variable {α : Type} [DecidableEq α]

def walk : List α → List α → Bool × List Event
  | [], ys => (ys.isEmpty, [moveL, moveR])
  | _ :: _, [] => (false, [moveL, moveR])
  | x :: xs, y :: ys =>
    let rest := if x = y then walk xs ys else (false, [])
    (rest.1, [moveL, moveR, readL, readR] ++ rest.2)
termination_by xs _ => xs.length

/-- The int array producer cannot fault once acquired. Faults here also let us compare
    the exception paths of the surrounding LINQ loop with instrumented enumerators. -/
def run (xs ys : List α) (fault : Option Event := none) : Trace :=
  if fault = some openL then (none, [openL])
  else if fault = some openR then (none, [openL, openR, closeL])
  else
    let (b, events) := walk xs ys
    let calls := match fault with
      | some e => events.take (events.idxOf e + 1)
      | none => events
    let log := [openL, openR] ++ calls ++ [closeR, closeL]
    (if fault.any (log.contains ·) then none else some b, log)

theorem cleanup (xs ys : List α) (fault : Option Event) :
    (fault = some openL ∧ run xs ys fault = (none, [openL])) ∨
    (fault = some openR ∧ run xs ys fault = (none, [openL, openR, closeL])) ∨
    ∃ calls, (run xs ys fault).2 = [openL, openR] ++ calls ++ [closeR, closeL] := by
  unfold run
  split
  · exact .inl ⟨by assumption, rfl⟩
  split
  · exact .inr (.inl ⟨by assumption, rfl⟩)
  · exact .inr (.inr ⟨_, rfl⟩)

theorem walk_eq (xs ys : List α) : (walk xs ys).1 = decide (xs = ys) := by
  induction xs generalizing ys with
  | nil => cases ys <;> simp [walk]
  | cons x xs ih =>
    cases ys with
    | nil => simp [walk]
    | cons y ys =>
      by_cases h : x = y <;> simp [walk, h, ih]

/-- ReverseIterator buffers the array on first advance. With two empty arrays the
    runtime instead compares two empty spans and acquires no enumerator. -/
def recent (xs ys : List α) : Trace :=
  if xs.isEmpty && ys.isEmpty then (some true, []) else run xs.reverse ys.reverse

theorem recent_eq (xs ys : List α) : (recent xs ys).1 = some (decide (xs = ys)) := by
  unfold recent
  split
  · rename_i h
    simp at h
    simp [h]
  · simp [run, walk_eq]

end Selvage.Program.Finite
